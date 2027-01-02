import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { ChatComposerHandoffService } from '../../../services/chat-composer-handoff.service';

// Module constants, not statics: this service loads at startup, and only these get inlined.
const WIDTH_STORAGE_KEY = 'atp.studio.orchestratorWidth';
// Defaults match the previous static `:host(.is-open) { width: min(640px,
// 96vw) }` cap so existing screenshots / Playwright runs continue to
// resolve to 640 px at common viewports.
const DOCK_DEFAULT = 640;
// Floor: narrower than this and the sidesheet header (project combo +
// close button) starts to wrap unpleasantly.
const DOCK_MIN = 360;
// Ceiling: anything wider squeezes the editor pane uselessly thin even
// at 1920 px viewports. Resize clamps to min(MAX_ABS, 96vw) at runtime.
const MAX_ABS = 1100;
// AGT-5860: beside a card the chat leaves the tabs their room.
const CARD_WIDTH_STORAGE_KEY = 'atp.studio.cardChatWidth';
const CARD_CLOSED_STORAGE_KEY = 'atp.studio.cardChatClosed';
const CARD_DEFAULT = 336;
const CARD_MIN = 300;

/** Shares the contextual dock's transient visibility and saved width with its hosts. */
@Injectable({ providedIn: 'root' })
export class OrchestratorPanelStateService {
  private readonly dockWidth = signal(readWidth(WIDTH_STORAGE_KEY, DOCK_DEFAULT, DOCK_MIN));
  private readonly cardWidth = signal(readWidth(CARD_WIDTH_STORAGE_KEY, CARD_DEFAULT, CARD_MIN));
  /** The view beside the chat is a card page; it keeps its own width and its own open state. */
  private readonly besideCard = signal(false);
  private readonly _open = signal(false);

  private readonly handoff = inject(ChatComposerHandoffService);

  readonly width = computed(() => this.besideCard() ? this.cardWidth() : this.dockWidth());
  readonly open = this._open.asReadonly();

  /** Whether the card page and the chat fit beside each other. */
  private readonly room = typeof matchMedia === 'function' ? matchMedia('(min-width: 1000px)') : null;

  constructor() {
    // The window crossed the width: the chat follows as if the card had just opened.
    this.room?.addEventListener('change', () => {
      if (this.besideCard()) this.onNavigation(true);
    });
    // AGT-5177: text handed to the composer (a work-app reference) opens the dock,
    // whose composer then takes it.
    effect(() => {
      if (this.handoff.pending()) untracked(() => this._open.set(true));
    });
    // "Ask about this line" on a card opens it without a text.
    effect(() => {
      if (this.handoff.opened()) untracked(() => this._open.set(true));
    });
  }

  /** The person opens or closes the chat. Beside a card on a wide screen that choice stays in this browser. */
  setOpen(open: boolean): void {
    this._open.set(open);
    if (this.besideCard() && this.room?.matches) store(CARD_CLOSED_STORAGE_KEY, open ? null : '1');
  }

  /** The view behind the chat changed: a card page with room shows the chat unless the person closed it there. */
  onNavigation(card: boolean): void {
    this.besideCard.set(card);
    if (card && this.room?.matches && read(CARD_CLOSED_STORAGE_KEY) === null) this._open.set(true);
    else this.closeOnNavigation();
  }

  /** Another view closes the dock, unless the way there brings a text the composer has not taken yet (AGT-5397). */
  closeOnNavigation(): void {
    if (!this.handoff.pending()) this._open.set(false);
  }

  /** The sidebar leads away; that is no wish to keep the chat closed beside cards. */
  leave(): void {
    this._open.set(false);
  }

  setWidth(px: number): void {
    const card = this.besideCard();
    const clamped = clamp(px, card ? CARD_MIN : DOCK_MIN);
    (card ? this.cardWidth : this.dockWidth).set(clamped);
    store(card ? CARD_WIDTH_STORAGE_KEY : WIDTH_STORAGE_KEY, String(clamped));
  }
}

/** Clamp a candidate width to [min, min(MAX_ABS, 96vw)]. */
function clamp(px: number, min: number): number {
  const vw = typeof window !== 'undefined' ? window.innerWidth : MAX_ABS;
  return Math.max(min, Math.min(MAX_ABS, Math.floor(vw * 0.96), Math.round(px)));
}

function readWidth(key: string, fallback: number, min: number): number {
  const parsed = parseInt(read(key) ?? '', 10);
  return Number.isFinite(parsed) ? clamp(parsed, min) : fallback;
}

// localStorage may throw in private mode or when it is full; the signals
// still hold the latest value for this session.
function read(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function store(key: string, value: string | null): void {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, value);
  } catch {
    // See read().
  }
}

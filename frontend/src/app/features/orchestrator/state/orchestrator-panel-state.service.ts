import { Injectable, effect, inject, signal, untracked } from '@angular/core';
import { ChatComposerHandoffService } from '../../../services/chat-composer-handoff.service';

/** Shares the contextual dock's transient visibility and saved width with its hosts. */
@Injectable({ providedIn: 'root' })
export class OrchestratorPanelStateService {
  private static readonly WIDTH_STORAGE_KEY = 'atp.studio.orchestratorWidth';
  // Defaults match the previous static `:host(.is-open) { width: min(640px,
  // 96vw) }` cap so existing screenshots / Playwright runs continue to
  // resolve to 640 px at common viewports.
  private static readonly DEFAULT = 640;
  // Floor: narrower than this and the sidesheet header (project combo +
  // close button) starts to wrap unpleasantly.
  private static readonly MIN = 360;
  // Ceiling: anything wider squeezes the editor pane uselessly thin even
  // at 1920 px viewports. Resize clamps to min(MAX_ABS, 96vw) at runtime.
  private static readonly MAX_ABS = 1100;

  private readonly _width = signal<number>(this.readInitial());
  private readonly _open = signal(false);

  private readonly handoff = inject(ChatComposerHandoffService);

  readonly width = this._width.asReadonly();
  readonly open = this._open.asReadonly();

  constructor() {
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

  setOpen(open: boolean): void {
    this._open.set(open);
  }

  /** Another view closes the dock, unless the way there brings a text the composer has not taken yet (AGT-5397). */
  closeOnNavigation(): void {
    if (!this.handoff.pending()) this._open.set(false);
  }

  setWidth(px: number): void {
    const clamped = this.clamp(px);
    this._width.set(clamped);
    try {
      localStorage.setItem(OrchestratorPanelStateService.WIDTH_STORAGE_KEY, String(clamped));
    } catch {
      // localStorage may throw in private mode or storage-full scenarios.
      // The in-memory signal still tracks the latest value for this session.
    }
  }

  /**
   * Clamp a candidate width to [MIN, min(MAX_ABS, 96vw)]. Exposed so the
   * resize-drag handler can pre-clamp the live drag value to drive a
   * visually accurate cursor without committing it to storage.
   */
  clamp(px: number): number {
    const vw = typeof window !== 'undefined' ? window.innerWidth : OrchestratorPanelStateService.MAX_ABS;
    const max = Math.min(OrchestratorPanelStateService.MAX_ABS, Math.floor(vw * 0.96));
    return Math.max(OrchestratorPanelStateService.MIN, Math.min(max, Math.round(px)));
  }

  private readInitial(): number {
    try {
      const raw = localStorage.getItem(OrchestratorPanelStateService.WIDTH_STORAGE_KEY);
      if (!raw) return OrchestratorPanelStateService.DEFAULT;
      const parsed = parseInt(raw, 10);
      if (!Number.isFinite(parsed)) return OrchestratorPanelStateService.DEFAULT;
      return this.clamp(parsed);
    } catch {
      return OrchestratorPanelStateService.DEFAULT;
    }
  }
}

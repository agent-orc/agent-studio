import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, effect, inject, input, model, signal,
  untracked, viewChild,
} from '@angular/core';

let nextSheetId = 0;

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

/** Keys that scroll the sheet. The page behind it must not see them (DR-19). */
const SCROLL_KEYS: ReadonlySet<string> = new Set(['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End']);

/** A pull of this many pixels closes the sheet; a shorter one lets it glide back. */
const SWIPE_CLOSE_PX = 80;

interface SheetHistoryState {
  readonly mobileSheet?: number;
}

function sheetEntry(): number | undefined {
  return (window.history.state as SheetHistoryState | null)?.mobileSheet;
}

/**
 * Panel that rises from the bottom edge, used by the phone view and by the
 * phone layouts of the Studio. It closes with the browser back button, Escape,
 * a tap outside and, with `swipe`, a pull down. It keeps the focus inside
 * while open and returns it to the control that opened it.
 * Opening adds a history entry with the same address, so Back closes the
 * sheet instead of leaving the page. A sheet can open another one above it
 * when that one stands later in the page.
 */
@Component({
  selector: 'app-mobile-sheet',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-sheet.html',
  styleUrl: './mobile-sheet.scss',
})
export class MobileSheetComponent {
  readonly open = model(false);
  /** Accessible name of the dialog. */
  readonly label = input.required<string>();
  /** A pull down closes the sheet while its content is scrolled to the top. */
  readonly swipe = input(false);
  /** Distance in pixels the finger has pulled the sheet down. */
  protected readonly drag = signal(0);

  private readonly id = ++nextSheetId;
  private readonly injector = inject(Injector);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private opener: HTMLElement | null = null;
  private pushed = false;
  private swipeStart: number | null = null;

  constructor() {
    effect(() => {
      if (this.open()) untracked(() => this.onOpened());
    });
    const onPop = () => {
      if (this.pushed && sheetEntry() !== this.id) {
        this.pushed = false;
        this.finishClose();
      }
    };
    // Escape works while the focus is still on the opener, before it moves into the panel.
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || !this.open()) return;
      // Another sheet lies on top of this one.
      if (this.pushed && sheetEntry() !== this.id) return;
      event.preventDefault();
      event.stopPropagation();
      this.close();
    };
    window.addEventListener('popstate', onPop);
    document.addEventListener('keydown', onKey);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('popstate', onPop);
      document.removeEventListener('keydown', onKey);
      if (this.pushed && sheetEntry() === this.id) window.history.back();
    });
  }

  /** Close the sheet and drop the history entry it added. */
  close(): void {
    this.closeThen(() => undefined);
  }

  /**
   * Close the sheet and run `next`. The step back in the history finishes
   * later, so `next` waits for it: an address it adds then follows the page
   * below the sheet, and the step back does not undo it.
   */
  closeThen(next: () => void): void {
    if (!this.open()) return;
    const ownsEntry = this.pushed && sheetEntry() === this.id;
    this.pushed = false;
    this.finishClose();
    if (!ownsEntry) {
      next();
      return;
    }
    window.addEventListener('popstate', () => next(), { once: true });
    window.history.back();
  }

  /**
   * Close the sheet for a navigation started inside it. Returns true when the
   * current history entry is the one the sheet added, so the caller replaces it
   * instead of adding another.
   */
  release(): boolean {
    const ownsEntry = this.pushed && sheetEntry() === this.id;
    this.pushed = false;
    this.opener = null;
    this.open.set(false);
    return ownsEntry;
  }

  onKeydown(event: KeyboardEvent): void {
    if (SCROLL_KEYS.has(event.key)) event.stopPropagation();
    if (event.key !== 'Tab') return;
    const panel = this.panel()?.nativeElement;
    if (!panel) return;
    const items = [...panel.querySelectorAll<HTMLElement>(FOCUSABLE)];
    if (items.length === 0) {
      event.preventDefault();
      panel.focus();
      return;
    }
    const first = items[0];
    const last = items[items.length - 1];
    const active = document.activeElement;
    if (event.shiftKey && (active === first || active === panel)) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && active === last) {
      event.preventDefault();
      first.focus();
    }
  }

  protected startSwipe(event: TouchEvent): void {
    const atTop = (this.panel()?.nativeElement.scrollTop ?? 0) <= 0;
    this.swipeStart = this.swipe() && atTop && event.touches.length === 1 ? event.touches[0].clientY : null;
  }

  protected moveSwipe(event: TouchEvent): void {
    if (this.swipeStart === null) return;
    const distance = event.touches[0].clientY - this.swipeStart;
    // The finger moves up first: this touch scrolls the content.
    if (distance < 0 && this.drag() === 0) {
      this.swipeStart = null;
      return;
    }
    this.drag.set(Math.max(0, distance));
    if (event.cancelable) event.preventDefault();
  }

  protected endSwipe(): void {
    const close = this.drag() >= SWIPE_CLOSE_PX;
    this.cancelSwipe();
    if (close) this.close();
  }

  protected cancelSwipe(): void {
    this.swipeStart = null;
    this.drag.set(0);
  }

  private onOpened(): void {
    this.opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    if (!this.pushed) {
      window.history.pushState({ ...(window.history.state ?? {}), mobileSheet: this.id }, '', window.location.href);
      this.pushed = true;
    }
    afterNextRender(() => {
      const panel = this.panel()?.nativeElement;
      (panel?.querySelector<HTMLElement>(FOCUSABLE) ?? panel)?.focus();
    }, { injector: this.injector });
  }

  private finishClose(): void {
    this.open.set(false);
    const opener = this.opener;
    this.opener = null;
    if (opener?.isConnected) opener.focus();
  }
}

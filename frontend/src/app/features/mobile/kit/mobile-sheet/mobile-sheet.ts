import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, effect, inject, input, model, untracked,
  viewChild,
} from '@angular/core';

let nextSheetId = 0;

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

interface SheetHistoryState {
  readonly mobileSheet?: number;
}

function sheetEntry(): number | undefined {
  return (window.history.state as SheetHistoryState | null)?.mobileSheet;
}

/**
 * Panel that rises from the bottom edge. It closes with the browser back
 * button, Escape and a tap outside, and keeps the focus inside while open.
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

  private readonly id = ++nextSheetId;
  private readonly injector = inject(Injector);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private opener: HTMLElement | null = null;
  private pushed = false;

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
    if (!this.open()) return;
    const ownsEntry = this.pushed && sheetEntry() === this.id;
    this.pushed = false;
    this.finishClose();
    if (ownsEntry) window.history.back();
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

import { ChangeDetectionStrategy, Component, DestroyRef, inject, input, output } from '@angular/core';

/** How long the bar offers "Undo" before the action is sent. */
export const MOBILE_UNDO_MS = 5000;

/**
 * Bar with a text and "Undo" for five seconds. The action is sent once: when
 * the time ends, or earlier when the person leaves the page (the bar is
 * destroyed or the browser hides the page). "Undo" drops it unsent.
 */
@Component({
  selector: 'app-mobile-undo',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-undo.html',
  styleUrl: './mobile-undo.scss',
})
export class MobileUndoComponent {
  readonly message = input.required<string>();
  /** Sends the action; runs at most once. */
  readonly send = input.required<() => void>();
  /** The person chose "Undo"; the action was not sent. */
  readonly undone = output<void>();
  /** The time ended and the action was sent. */
  readonly sent = output<void>();

  private settled = false;
  private readonly timer = setTimeout(() => {
    if (this.flush()) this.sent.emit();
  }, MOBILE_UNDO_MS);

  constructor() {
    const onPageHide = () => this.flush();
    window.addEventListener('pagehide', onPageHide);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('pagehide', onPageHide);
      this.flush();
    });
  }

  undo(): void {
    if (this.settled) return;
    this.settled = true;
    clearTimeout(this.timer);
    this.undone.emit();
  }

  private flush(): boolean {
    if (this.settled) return false;
    this.settled = true;
    clearTimeout(this.timer);
    this.send()();
    return true;
  }
}

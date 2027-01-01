import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, input, linkedSignal, output, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/pending-button.directive';

/** "50 of 1,204 …" and the button for the rest. Renders nothing for a list that was complete from the start. */
@Component({
  selector: 'app-decision-list-count',
  standalone: true,
  imports: [DecimalPipe, PendingButtonDirective],
  templateUrl: './decision-list-count.html',
  styleUrl: './decision-list-count.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionListCountComponent {
  readonly shown = input.required<number>();
  readonly total = input.required<number | null | undefined>();
  readonly noun = input.required<string>();
  readonly loading = input(false);
  readonly allRequested = output<void>();
  readonly rest = computed(() => {
    const total = this.total() ?? 0;
    return total > this.shown() ? total : null;
  });
  /** Belongs to one list size, so another decision never inherits the confirmation. */
  readonly requested = linkedSignal({ source: this.total, computation: () => false });
  private readonly complete = viewChild<ElementRef<HTMLElement>>('complete');

  constructor() {
    // The button that had focus is gone once the list is complete.
    effect(() => {
      const line = this.complete()?.nativeElement;
      if (line && (!document.activeElement || document.activeElement === document.body)) line.focus({ preventScroll: true });
    });
  }

  request(): void {
    this.requested.set(true);
    this.allRequested.emit();
  }
}

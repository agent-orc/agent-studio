import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { JournalStep } from '../models/journal.model';

const NAMES: Readonly<Record<JournalStep['id'], string>> = {
  fault: 'Fault', cause: 'Cause', proposal: 'Proposal', trial: 'Trial', result: 'Result', standard: 'Standard',
};

/** How many improvements stand at each of the six steps, in the order an improvement takes them. */
@Component({
  selector: 'app-journal-steps',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './journal-steps.html',
  styleUrl: './journal-steps.scss',
})
export class JournalStepsComponent {
  readonly steps = input.required<readonly JournalStep[]>();
  protected readonly total = computed(() => this.steps().reduce((sum, step) => sum + step.count, 0));
  protected readonly names = NAMES;
}

import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { TitleCasePipe } from '@angular/common';
import { RECOMMENDATION_LABELS, type ChangeVerdict, type ExpectedEffect } from '../decision-record';

/** AGT-4980: the Organisation department's expected effect or verdict on one step of a change record. */
@Component({
  selector: 'app-change-watch-step',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TitleCasePipe],
  templateUrl: './change-watch-step.component.html',
  styleUrl: './change-watch-step.component.scss',
})
export class ChangeWatchStepComponent {
  readonly expected = input<ExpectedEffect | null | undefined>(null);
  readonly verdict = input<ChangeVerdict | null | undefined>(null);
  protected readonly recommendationLabels = RECOMMENDATION_LABELS;
}

import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { CardStepView } from '../../models/card-steps';

/** The steps of one card with their times: in the sheet on Now and on the card page. */
@Component({
  selector: 'app-mobile-steps',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-steps.html',
  styleUrl: './mobile-steps.scss',
})
export class MobileStepsComponent {
  readonly steps = input.required<readonly CardStepView[]>();
}

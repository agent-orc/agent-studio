import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { ResultBar } from '../improvement-way/improvement-way-steps';

/** The measured weeks before and after a change as bars on one scale. The improvements list and the journal use it. */
@Component({
  selector: 'app-result-bars',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './result-bars.html',
  styleUrl: './result-bars.scss',
})
export class ResultBarsComponent {
  readonly bars = input.required<readonly ResultBar[]>();
}

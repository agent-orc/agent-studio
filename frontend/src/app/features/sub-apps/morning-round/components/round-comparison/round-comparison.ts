import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { JUDGEMENT_TONES, type Judgement, type RoundBoardMember } from '../../../../report-widgets';

const WORDS: Readonly<Record<Judgement, string | null>> = { good: 'Better', watch: 'Watch', worse: 'Worse', same: null };

/** The figures of a role beside those of the days before. */
@Component({
  selector: 'app-round-comparison',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-comparison.html',
  styleUrl: './round-comparison.scss',
})
export class RoundComparisonComponent {
  readonly comparison = input.required<RoundBoardMember['comparison']>();

  protected readonly tones = JUDGEMENT_TONES;
  protected readonly words = WORDS;
}

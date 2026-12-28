import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { JUDGEMENT_TONES, type RoundBoardMember } from '../../../../report-widgets';

/** The three key figures of a role, each with its comparison. */
@Component({
  selector: 'app-round-key-figures',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-key-figures.html',
  styleUrl: './round-key-figures.scss',
})
export class RoundKeyFiguresComponent {
  readonly figures = input.required<RoundBoardMember['key']>();

  protected readonly tones = JUDGEMENT_TONES;
}

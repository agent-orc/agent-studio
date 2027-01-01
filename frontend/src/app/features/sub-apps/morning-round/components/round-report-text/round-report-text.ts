import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { OldFigure, RoundPageText, SourceContext } from '../../models/round-page';
import { stampText } from '../../models/round-text';
import { RoundTextMarksComponent } from '../round-text-marks/round-text-marks';

/** The written report: four parts, or the main sentence and its details, with mark, sources and values that are not current any more. */
@Component({
  selector: 'app-round-report-text',
  imports: [RoundTextMarksComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-report-text.html',
  styleUrl: './round-report-text.scss',
})
export class RoundReportTextComponent {
  readonly text = input.required<RoundPageText>();
  readonly old = input.required<readonly OldFigure[]>();
  /** When the live figure was read. */
  readonly figureReadAt = input.required<number | null>();
  readonly context = input.required<SourceContext>();
  readonly now = input.required<number>();

  protected readonly written = computed(() => stampText(new Date(this.text().writtenAtUtc), new Date(this.now())));
  protected readonly read = computed(() => stampText(new Date(this.figureReadAt() ?? this.now()), new Date(this.now())));
}

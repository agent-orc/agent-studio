import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MARKS, sourceLinks, type SourceContext } from '../../models/round-page';
import type { RoundMark, RoundSource } from '../../models/round-record';

/** How certain a text is, and the pages it comes from; a card shows its current lane. An objection has sources and no mark. */
@Component({
  selector: 'app-round-text-marks',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-text-marks.html',
  styleUrl: './round-text-marks.scss',
})
export class RoundTextMarksComponent {
  readonly mark = input<RoundMark | null>(null);
  readonly sources = input.required<readonly RoundSource[]>();
  readonly context = input.required<SourceContext>();

  protected readonly shown = computed(() => {
    const mark = this.mark();
    return mark && (MARKS[mark] ?? MARKS.unknown);
  });
  protected readonly links = computed(() => sourceLinks(this.sources(), this.context()));
}

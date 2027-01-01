import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { JUDGEMENT_TONES } from '../../models/judgement-tones';
import type { RoundWidget } from '../../models/round-widget';

/** The key figure of a widget with its comparison, or why there is none. */
@Component({
  selector: 'app-widget-headline',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './widget-headline.html',
  styleUrl: './widget-headline.scss',
})
export class WidgetHeadlineComponent {
  readonly widget = input.required<RoundWidget>();

  protected readonly tone = computed(() => JUDGEMENT_TONES[this.widget().headline.judgement]);
}

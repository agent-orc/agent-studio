import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { JUDGEMENT_TONES } from '../../models/judgement-tones';
import { chartValues, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';

@Component({
  selector: 'app-list-chart',
  imports: [ChartPointDirective, ChartPointsDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './list-chart.html',
  styleUrl: './list-chart.scss',
})
export class ListChartComponent {
  readonly chart = input.required<ChartOf<'list'>>();
  readonly size = input.required<ChartSize>();

  protected readonly large = computed(() => this.size() === 'large');
  protected readonly tips = computed(() => chartValues(this.chart()).map(tooltipText));
  protected readonly tones = JUDGEMENT_TONES;
}

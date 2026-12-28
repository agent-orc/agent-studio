import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { injectChartBox } from '../../layout/chart-box';
import { deadlinesLayout } from '../../layout/deadlines-layout';
import { chartValues, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';

@Component({
  selector: 'app-deadlines-chart',
  imports: [ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './deadlines-chart.html',
  styleUrl: './deadlines-chart.scss',
})
export class DeadlinesChartComponent {
  readonly chart = input.required<ChartOf<'deadlines'>>();
  readonly size = input.required<ChartSize>();

  protected readonly large = computed(() => this.size() === 'large');
  /** The moment of the data; "Now" stands there. */
  readonly asOfUtc = input.required<string>();

  private readonly frame = injectChartBox();
  protected readonly tips = computed(() => chartValues(this.chart()).map(tooltipText));
  protected readonly layout = computed(() => deadlinesLayout(this.chart(), this.asOfUtc(), this.frame.widthFor(this.size()), this.size()));
}

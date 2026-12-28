import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { amountText, chartValues, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';

@Component({
  selector: 'app-bars-chart',
  imports: [ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './bars-chart.html',
  styleUrl: './bars-chart.scss',
})
export class BarsChartComponent {
  readonly chart = input.required<ChartOf<'bars'>>();
  readonly size = input.required<ChartSize>();

  protected readonly large = computed(() => this.size() === 'large');
  protected readonly tips = computed(() => chartValues(this.chart()).map(tooltipText));
  protected readonly rows = computed(() => {
    const top = Math.max(0, ...this.chart().rows.map(row => row.value));
    return this.chart().rows.map(row => ({
      ...row, share: top > 0 ? Math.max(0, row.value / top * 100) : 0, amount: amountText(row.value, this.chart().unit),
    }));
  });
}

import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { clamp } from '../../layout/label-layout';
import { amountText, chartValues, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';
import { ChartLegendComponent, type LegendEntry } from '../chart-legend/chart-legend';

/** From more than this many points between now and the mark a row stands out. */
const CLEAR_CHANGE = 5;

@Component({
  selector: 'app-meter-chart',
  imports: [ChartLegendComponent, ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './meter-chart.html',
  styleUrl: './meter-chart.scss',
})
export class MeterChartComponent {
  readonly chart = input.required<ChartOf<'meter'>>();
  readonly size = input.required<ChartSize>();

  protected readonly large = computed(() => this.size() === 'large');
  protected readonly tips = computed(() => chartValues(this.chart()).map(tooltipText));
  protected readonly rows = computed(() => this.chart().rows.map(row => ({
    label: row.label, amount: amountText(row.value, '%'),
    share: clamp(row.value, 0, 100), mark: clamp(row.mark, 0, 100),
    changed: Math.abs(row.mark - row.value) > CLEAR_CHANGE,
  })));
  protected readonly legend = computed((): LegendEntry[] => [{ mark: 'data', text: 'Now' }, { mark: 'marker', text: this.chart().markLabel }]);
}

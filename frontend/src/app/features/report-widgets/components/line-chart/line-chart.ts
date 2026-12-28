import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { injectChartBox } from '../../layout/chart-box';
import { lineLayout } from '../../layout/line-layout';
import { chartValues, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';
import { ChartLegendComponent, type LegendEntry } from '../chart-legend/chart-legend';

@Component({
  selector: 'app-line-chart',
  imports: [ChartLegendComponent, ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './line-chart.html',
  styleUrl: './line-chart.scss',
})
export class LineChartComponent {
  readonly chart = input.required<ChartOf<'line'>>();
  readonly size = input.required<ChartSize>();

  private readonly frame = injectChartBox();
  protected readonly large = computed(() => this.size() === 'large');
  private readonly values = computed(() => chartValues(this.chart()));
  protected readonly tips = computed(() => this.values().map(tooltipText));
  protected readonly layout = computed(() =>
    lineLayout(this.chart(), this.values().map(value => value.label), this.frame.widthFor(this.size()), this.size()));
  protected readonly legend = computed((): LegendEntry[] | null => {
    const { expected, before } = this.chart();
    if (!expected?.length && !before?.length) return null;
    return [
      { mark: 'line', text: 'This week' },
      ...(expected?.length ? [{ mark: 'line-expected', text: 'Expected' } as const] : []),
      ...(before?.length ? [{ mark: 'line-before', text: 'Last week' } as const] : []),
    ];
  });
}

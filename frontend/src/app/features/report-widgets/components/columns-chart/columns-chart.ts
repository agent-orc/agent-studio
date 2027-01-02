import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { injectChartBox } from '../../layout/chart-box';
import { columnsLayout } from '../../layout/columns-layout';
import { chartValues, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';
import { ChartLegendComponent, type LegendEntry } from '../chart-legend/chart-legend';

@Component({
  selector: 'app-columns-chart',
  imports: [ChartLegendComponent, ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './columns-chart.html',
  styleUrl: './columns-chart.scss',
})
export class ColumnsChartComponent {
  readonly chart = input.required<ChartOf<'columns'>>();
  readonly size = input.required<ChartSize>();

  private readonly frame = injectChartBox();
  protected readonly large = computed(() => this.size() === 'large');
  protected readonly layout = computed(() => columnsLayout(this.chart(), this.frame.widthFor(this.size()), this.frame.box()?.wideScreen ?? true));
  protected readonly tips = computed(() => chartValues(this.chart()).map(tooltipText));
  protected readonly legend = computed((): LegendEntry[] | null => {
    const groups = this.chart().groups;
    return groups ? [{ mark: 'data', text: groups[0] }, { mark: 'quiet', text: groups[1] }] : null;
  });
}

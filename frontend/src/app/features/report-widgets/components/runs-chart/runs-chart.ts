import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { injectChartBox } from '../../layout/chart-box';
import { chartValues, redRuns, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';
import { ChartLegendComponent, type LegendEntry } from '../chart-legend/chart-legend';

const STACKED_BELOW = 420;
/** The name, the number and the gaps beside the runs. */
const SIDE_TEXTS = 192;
const CELL_GAP = 2;

@Component({
  selector: 'app-runs-chart',
  imports: [ChartLegendComponent, ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './runs-chart.html',
  styleUrl: './runs-chart.scss',
})
export class RunsChartComponent {
  readonly chart = input.required<ChartOf<'runs'>>();
  readonly size = input.required<ChartSize>();

  protected readonly large = computed(() => this.size() === 'large');
  protected readonly tips = computed(() => chartValues(this.chart()).map(tooltipText));
  private readonly frame = injectChartBox();
  /** On a narrow chart the name and the number stand above the runs. */
  protected readonly stacked = computed(() => this.large() && this.frame.widthFor('large') < STACKED_BELOW);
  protected readonly rows = computed(() => {
    const width = this.frame.widthFor(this.size()) - (this.large() && !this.stacked() ? SIDE_TEXTS : 0);
    const fitting = Math.max(1, Math.floor((width + CELL_GAP) / ((this.large() ? 9 : 3) + CELL_GAP)));
    return this.chart().rows.map(row => ({ ...row, red: redRuns(row.runs), perLine: Math.max(1, Math.min(row.runs.length, fitting)) }));
  });
  protected readonly legend: readonly LegendEntry[] = [{ mark: 'data', text: 'Green run' }, { mark: 'bad', text: 'Red run' }];
}

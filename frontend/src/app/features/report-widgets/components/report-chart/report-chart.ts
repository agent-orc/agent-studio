import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { Chart, ChartSize } from '../../models/round-widget';
import { BarsChartComponent } from '../bars-chart/bars-chart';
import { ColumnsChartComponent } from '../columns-chart/columns-chart';
import { DeadlinesChartComponent } from '../deadlines-chart/deadlines-chart';
import { GridChartComponent } from '../grid-chart/grid-chart';
import { LineChartComponent } from '../line-chart/line-chart';
import { ListChartComponent } from '../list-chart/list-chart';
import { MeterChartComponent } from '../meter-chart/meter-chart';
import { PartsChartComponent } from '../parts-chart/parts-chart';
import { RunsChartComponent } from '../runs-chart/runs-chart';

/** Draws a chart in its form. */
@Component({
  selector: 'app-report-chart',
  imports: [
    BarsChartComponent, ColumnsChartComponent, DeadlinesChartComponent, GridChartComponent, LineChartComponent,
    ListChartComponent, MeterChartComponent, PartsChartComponent, RunsChartComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './report-chart.html',
  styleUrl: './report-chart.scss',
  host: { role: 'group', '[attr.aria-label]': 'spoken()', '[attr.data-form]': 'chart().form' },
})
export class ReportChartComponent {
  readonly chart = input.required<Chart>();
  readonly size = input.required<ChartSize>();
  /** Name and headline for screen readers. */
  readonly spoken = input.required<string>();
  readonly asOfUtc = input.required<string>();
}

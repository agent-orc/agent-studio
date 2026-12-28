import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { captionOf, hasValues, spokenHeadline } from '../../models/chart-values';
import type { RoundWidget } from '../../models/round-widget';
import { ReportChartComponent } from '../report-chart/report-chart';
import { WidgetHeadlineComponent } from '../widget-headline/widget-headline';

/** A widget as the content of a tile: headline, small chart and caption. The page owns the frame around it. */
@Component({
  selector: 'app-report-widget-tile',
  imports: [ReportChartComponent, WidgetHeadlineComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './report-widget-tile.html',
  styleUrl: './report-widget-tile.scss',
  host: { role: 'group', '[attr.aria-label]': 'widget().name' },
})
export class ReportWidgetTileComponent {
  readonly widget = input.required<RoundWidget>();

  protected readonly chart = computed(() => {
    const { state, chart } = this.widget();
    return state === 'ready' && chart && hasValues(chart) ? chart : null;
  });
  protected readonly caption = computed(() => this.widget().state === 'ready' ? captionOf(this.widget()) : null);
  protected readonly spoken = computed(() => spokenHeadline(this.widget().name, this.widget().headline));
}

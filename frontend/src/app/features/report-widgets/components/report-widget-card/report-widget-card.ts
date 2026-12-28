import { ChangeDetectionStrategy, Component, computed, input, linkedSignal } from '@angular/core';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { chartValues, hasValues, spokenHeadline } from '../../models/chart-values';
import type { RoundWidget } from '../../models/round-widget';
import { ReportChartComponent } from '../report-chart/report-chart';
import { WidgetHeadlineComponent } from '../widget-headline/widget-headline';

/** A widget in a report: title, sentence, source and the large chart, which can also be read as a table. */
@Component({
  selector: 'app-report-widget-card',
  imports: [ReportChartComponent, WidgetHeadlineComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './report-widget-card.html',
  styleUrl: './report-widget-card.scss',
})
export class ReportWidgetCardComponent {
  readonly widget = input.required<RoundWidget>();

  private readonly widgetId = computed(() => this.widget().id);
  /** Another widget starts with its chart; new data of the same widget keeps the choice. */
  protected readonly asTable = linkedSignal({ source: this.widgetId, computation: () => false });
  protected readonly chart = computed(() => {
    const { state, chart } = this.widget();
    return state === 'ready' && chart && hasValues(chart) ? chart : null;
  });
  protected readonly rows = computed(() => {
    const chart = this.chart();
    return chart ? chartValues(chart).map(({ label, facts }) => ({ label, value: facts.join(', ') })) : [];
  });
  protected readonly sentence = computed(() => this.widget().sentence.trim().replace(/\.$/, ''));
  protected readonly spoken = computed(() => spokenHeadline(this.widget().name, this.widget().headline));
  protected readonly sourceHref = computed(() => withRouteSegment(window.location.hash, this.widget().source.route));
}

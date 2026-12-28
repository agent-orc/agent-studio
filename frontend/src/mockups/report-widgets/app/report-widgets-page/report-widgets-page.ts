import { ChangeDetectionStrategy, Component } from '@angular/core';
import { ReportWidgetCardComponent, ReportWidgetTileComponent, type RoundBoardMember, type RoundWidget } from '../../../../app/features/report-widgets';
import { EDGE_CASES, notMeasured, ROUND_MEMBER, widgetOf } from '../../../../app/features/report-widgets/testing/round-widgets.fixture';

/** Exists only for `e2e/report-widgets`: every form small and large. `?data=one|zero|largest|not-measured` shows other data. */
@Component({
  selector: 'mockup-report-widgets-page',
  imports: [ReportWidgetCardComponent, ReportWidgetTileComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './report-widgets-page.html',
  styleUrl: './report-widgets-page.scss',
})
export class ReportWidgetsPageComponent {
  protected readonly widgets = widgetsFor(new URLSearchParams(location.search).get('data'), ROUND_MEMBER);
}

function widgetsFor(data: string | null, member: RoundBoardMember): readonly RoundWidget[] {
  if (data === 'one' || data === 'zero' || data === 'largest') return EDGE_CASES[data].map(chart => widgetOf(chart));
  if (data === 'not-measured') return member.widgets.flatMap(widget => widget.chart ? [notMeasured(widget.chart, widget.id)] : []);
  return member.widgets;
}

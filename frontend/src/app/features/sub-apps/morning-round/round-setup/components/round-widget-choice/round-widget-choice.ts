import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { teamHref } from '../../../../../../core/navigation/studio-route';
import { ReportWidgetTileComponent } from '../../../../../report-widgets';
import { SubAppRouteService } from '../../../../services/sub-app-route.service';
import type { RoundProject } from '../../../models/round-project';
import { widgetWish, type WishSubject } from '../../models/round-skill';
import { loaded } from '../../models/setup-part';
import type { SetupPerson } from '../../models/setup-person';
import { RoundSetupService } from '../../services/round-setup.service';
import { SetupPartNoteComponent } from '../setup-part-note/setup-part-note';

const MOST_IN_REPORT = 4;

/** The widgets of one role with their figures: exactly one stands on the overview, one to four in the report. */
@Component({
  selector: 'app-round-widget-choice',
  imports: [ReportWidgetTileComponent, SetupPartNoteComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-widget-choice.html',
  styleUrl: './round-widget-choice.scss',
})
export class RoundWidgetChoiceComponent {
  private readonly route = inject(SubAppRouteService);
  protected readonly setup = inject(RoundSetupService);

  readonly person = input.required<SetupPerson>();
  readonly project = input.required<RoundProject>();
  readonly wish = output<WishSubject>();

  private readonly member = computed(() => loaded(this.setup.board())?.find(member => member.roleId === this.person().role.id) ?? null);
  protected readonly options = computed(() => {
    const member = this.member();
    if (!member) return [];
    const { overview, report } = this.setup.choiceOf(member);
    return member.widgets.map(widget => {
      const inReport = report.includes(widget.id);
      return {
        widget, inReport, onOverview: overview === widget.id,
        // The last one stays, and a fifth one does not fit.
        fixed: inReport ? report.length === 1 : report.length >= MOST_IN_REPORT,
      };
    });
  });
  protected readonly count = computed(() => this.options().filter(option => option.inReport).length);
  protected readonly rule = computed(() => this.count() >= MOST_IN_REPORT ? 'The report is full: it holds four widgets at most.'
    : this.count() === 1 ? 'The report keeps at least one widget.' : null);
  protected readonly failure = computed(() => this.setup.choiceFailure(this.person().role.id));
  protected readonly who = computed(() => this.person().name ?? this.person().role.title);
  protected readonly heading = computed(() => {
    const { name, role } = this.person();
    return `Widgets of ${name ? `${name}, ${role.title}` : role.title}`;
  });
  protected readonly reportHref = computed(() => this.route.href([this.project().segment, this.person().role.id]));
  /** The page of the member in Studio, which holds what belongs to the person. */
  protected readonly lookHref = computed(() => {
    const id = this.person().memberId;
    return id && teamHref({ kind: 'team', teamMemberId: id, workspaceId: this.project().workspaceId }, window.location.hash);
  });

  protected ask(): void {
    this.wish.emit(widgetWish(this.person().role, this.person().name));
  }

  protected showOnOverview(id: string): void {
    const member = this.member();
    if (member) this.setup.choose(member.roleId, { ...this.setup.choiceOf(member), overview: id });
  }

  protected toggleReport(id: string): void {
    const member = this.member();
    if (!member) return;
    const choice = this.setup.choiceOf(member);
    const wanted = new Set(choice.report);
    if (!wanted.delete(id)) wanted.add(id);
    // In the order of the widgets, so that the report does not depend on the order of the clicks.
    const report = member.widgets.map(widget => widget.id).filter(widget => wanted.has(widget));
    if (report.length >= 1 && report.length <= MOST_IN_REPORT) this.setup.choose(member.roleId, { ...choice, report });
  }
}

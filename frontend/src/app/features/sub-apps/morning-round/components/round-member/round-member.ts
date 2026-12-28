import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { goalHref, teamHref } from '../../../../../core/navigation/studio-route';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import type { RoundProject } from '../../models/round-project';
import { portraitOf } from '../../models/round-role';
import { notStaffed, ready, seatLabel, type RoundSeat, type RoundStop } from '../../models/round-seat';
import { inSentence } from '../../models/round-text';
import { RoundAnswersService } from '../../services/round-answers.service';
import { RoundQuestionComponent } from '../round-question/round-question';
import { RoundTalkComponent } from '../round-talk/round-talk';

/** The page of one role: who holds it, the figure with what stands behind it, the goals, the latest report and the open questions. */
@Component({
  selector: 'app-round-member',
  imports: [RoundQuestionComponent, RoundTalkComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-member.html',
  styleUrl: './round-member.scss',
})
export class RoundMemberComponent {
  protected readonly answers = inject(RoundAnswersService);

  readonly seat = input.required<RoundSeat>();
  readonly project = input.required<RoundProject>();
  /** The next person of the round; null on the last page. */
  readonly next = input<RoundStop | null>(null);
  readonly minutesHref = input.required<string>();

  protected readonly member = computed(() => ready(this.seat().member));
  protected readonly absent = computed(() => notStaffed(this.seat()));
  protected readonly figure = computed(() => ready(this.seat().figure));
  protected readonly report = computed(() => {
    const member = this.member();
    return member && ready(member.report);
  });
  protected readonly goals = computed(() => {
    const member = this.member();
    return member && ready(member.goals);
  });
  /** Answered elsewhere or sent: such a question stands in the minutes only. */
  protected readonly questions = computed(() => this.answers.of(this.seat().role.id).filter(row => row.waiting));
  /** A question Studio answers elsewhere never goes to the minutes. */
  protected readonly answerable = computed(() => this.questions().some(row => row.question?.kind !== 'elsewhere'));
  protected readonly inSentence = inSentence;
  protected readonly portrait = computed(() => portraitOf(this.seat().role));
  protected readonly nextLabel = computed(() => {
    const next = this.next();
    return next && seatLabel(next.seat);
  });
  protected readonly reportHref = computed(() => this.teamHref(this.report()?.id));
  protected readonly memberHref = computed(() => this.teamHref());

  protected studioHref(route: string): string {
    return withRouteSegment(window.location.hash, route);
  }

  protected goalHref(key: string): string {
    return goalHref({ projectName: this.project().id, goalKey: key }, window.location.hash);
  }

  /** The page of the member, open at one report, or the Team page while nobody holds the role. */
  private teamHref(reportId?: string): string {
    return teamHref({
      kind: 'team', teamMemberId: this.member()?.id ?? null, workspaceId: this.project().workspaceId, ...(reportId ? { reportId } : {}),
    }, window.location.hash);
  }
}

import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { teamHref } from '../../../../core/navigation/studio-route';
import type { TeamGrantRenewal, TeamManageVerification } from '../../team-manage/team-manage';
import { TEAM_RIGHTS_DURATIONS, type TeamRightsDuration } from '../../../../models/team-standstill.model';
import type { TeamWork } from '../team-work.model';
import { workFacts, workNotice, workSentence } from '../work-sentence';

/** The first panel of the Work tab: does the team work, and if not, since when, why and what helps. */
@Component({
  selector: 'app-work-state-panel',
  imports: [OwnerStepUpComponent, PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './state-panel.html',
  styleUrl: './state-panel.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class StatePanelComponent {
  readonly work = input.required<TeamWork>();
  readonly now = input.required<Date>();
  readonly workspaceId = input.required<string>();
  /** How long a renewal lasts in this team; the button names it. */
  readonly duration = input<TeamRightsDuration>('7-days');
  readonly busy = input(false);
  readonly renewing = input(false);
  /** The server asked for a second factor before it renews. */
  readonly verifying = input<TeamManageVerification | null>(null);
  readonly renewal = input<TeamGrantRenewal | null>(null);
  readonly renew = output<void>();

  protected readonly notice = computed(() => workNotice(this.work().team, this.now()));
  protected readonly state = computed((): { tone: StatusTone; label: string } => {
    const notice = this.notice();
    if (notice) return { tone: 'warning', label: notice.label };
    return this.work().team.state === 'working' ? { tone: 'success', label: 'Working' } : { tone: 'warning', label: 'Partly working' };
  });
  protected readonly sentence = computed(() => this.notice()?.text ?? workSentence(workFacts(this.work()), this.now()));
  protected readonly renewLabel = computed(() =>
    TEAM_RIGHTS_DURATIONS.find(option => option.value === this.duration())?.renew ?? 'Renew now');
  protected readonly peopleHref = computed(() => teamHref({ kind: 'team', teamMemberId: null, tab: 'people', workspaceId: this.workspaceId() }));
  protected readonly manageHref = computed(() => teamHref({ kind: 'team', teamMemberId: null, tab: 'manage', workspaceId: this.workspaceId() }));
  protected readonly proposals = computed(() => {
    const { proposalsOpen: count, team } = this.work();
    return { count, label: `${count === 1 ? 'proposal' : 'proposals'} for ${team.canRenew ? 'you' : 'the owner'}` };
  });
  /** The used share of the week; null without a limit. */
  protected readonly weekShare = computed(() => {
    const { used, limit } = this.work().week;
    return limit > 0 ? Math.round(used / limit * 100) : null;
  });
  protected readonly skipped = computed(() => {
    const renewal = this.renewal();
    return renewal?.workspaceId === this.workspaceId() ? renewal.skipped.length : 0;
  });
}

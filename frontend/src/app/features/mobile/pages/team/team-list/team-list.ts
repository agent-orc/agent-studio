import { ChangeDetectionStrategy, Component, computed, inject, signal, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import type { StepUpTarget } from '../../../../../models/step-up.model';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import {
  goalProgress, goalSince, goalState, initial, lastRunText, limitText, memberState, memberTitle, renewalTexts, stepBar, teamLead, teamNotice,
  type TeamResult,
} from '../../../models/team-brief';
import { OFFLINE_REASON } from '../../../models/state-line';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { TeamBriefService } from '../../../services/team-brief.service';
import { age } from '../../now/models/now-text';
import { TeamResultsComponent } from '../team-results/team-results';

/** Results shown before "Show more". */
const FIRST_RESULTS = 5;

/** Does the team work, how far are the goals, and who did what. */
@Component({
  selector: 'app-mobile-team-list',
  imports: [
    MobileLinkDirective, MobilePageComponent, MobileSheetComponent, MobileStateComponent, OwnerStepUpComponent, PendingButtonDirective,
    StatusIndicatorComponent, TeamResultsComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-list.html',
  styleUrl: './team-list.scss',
})
export class TeamListComponent {
  protected readonly team = inject(TeamBriefService);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly connection = inject(MobileConnectionService);
  protected readonly offline = this.connection.offline;
  protected readonly offlineReason = OFFLINE_REASON;
  private readonly factorSheet = viewChild<MobileSheetComponent>('factorSheet');

  protected readonly busy = signal(false);
  /** The renewal the second factor confirms; the sheet is open while it is set. */
  protected readonly factor = signal<StepUpTarget | null>(null);
  protected readonly message = signal<string | null>(null);
  protected readonly renewed = signal(false);
  protected readonly all = signal(false);

  protected readonly lead = computed(() => {
    const brief = this.team.brief();
    return brief ? teamLead(brief) : null;
  });
  /** How old the copy on the screen is. Offline the line at the top names its time, as on the Now page. */
  protected readonly copyAge = computed(() => {
    const { at, fromCopy } = this.team.pageState();
    return fromCopy && at !== null && !this.offline() ? age(Date.now() - at) : null;
  });
  protected readonly notice = computed(() => {
    const brief = this.team.brief();
    return brief ? teamNotice(this.readOnly() ? { ...brief.team, canRenew: false } : brief.team, new Date()) : null;
  });
  protected readonly renewal = computed(() => renewalTexts(this.team.brief()?.team.permissionDuration));
  protected readonly goals = computed(() => {
    const brief = this.team.brief();
    return (brief?.goals ?? []).filter(goal => goal.kind === 'goal').map(goal => ({
      goal, state: goalState(goal, brief!.team.canRenew), since: goalSince(goal, new Date()), steps: stepBar(goal),
      progress: goalProgress(goal), path: ['goal', goal.project, goal.key],
    }));
  });
  protected readonly limits = computed(() => {
    const brief = this.team.brief();
    return (brief?.goals ?? []).filter(goal => goal.kind === 'limit').map(goal => ({
      goal, state: goalState(goal, brief!.team.canRenew), text: limitText(goal, brief!.team.canRenew), path: ['goal', goal.project, goal.key],
    }));
  });
  protected readonly members = computed(() => (this.team.brief()?.members ?? []).map(member => ({
    member, initial: initial(member.name), title: memberTitle(member), state: memberState(member), text: lastRunText(member, new Date()),
    path: ['member', member.id],
  })));
  protected readonly results = computed<readonly TeamResult[]>(() => {
    const activity = this.team.brief()?.activity ?? [];
    return this.all() ? activity : activity.slice(0, FIRST_RESULTS);
  });
  protected readonly more = computed(() => (this.team.brief()?.activity.length ?? 0) - this.results().length);

  constructor() {
    this.connection.describe(this.team.pageState);
    this.connection.onReturn(() => void this.team.load());
    void this.team.load();
  }

  protected async renew(verified = false): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.message.set(null);
    this.renewed.set(false);
    const outcome = await this.team.renew();
    this.busy.set(false);
    if (outcome.kind === 'renewed') this.renewed.set(true);
    else if (outcome.kind === 'failed') this.message.set(outcome.message);
    else if (verified) this.message.set('The second factor was not accepted. Please try again.');
    else this.factor.set(outcome.target);
  }

  protected factorClosed(open: boolean): void {
    if (!open) this.factor.set(null);
  }

  protected verified(): void {
    this.factorSheet()?.close();
    void this.renew(true);
  }
}

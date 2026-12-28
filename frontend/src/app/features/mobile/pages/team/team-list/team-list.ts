import { ChangeDetectionStrategy, Component, computed, inject, input, signal, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import type { StepUpTarget } from '../../../../../models/step-up.model';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { goalsLead } from '../../../models/goal-text';
import { TEAM_GOALS_TAB } from '../../../models/mobile-route';
import { renewalTexts, teamLead, teamNotice } from '../../../models/team-brief';
import { OFFLINE_REASON } from '../../../models/state-line';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService } from '../../../services/team-brief.service';
import { age } from '../../now/models/now-text';
import { TeamGoalsComponent } from '../team-goals/team-goals';
import { TeamPeopleComponent } from '../team-people/team-people';

export type TeamTab = 'people' | 'goals';

/** Does the team work: the notice about it and the renewal stand above both tabs, People and Goals. */
@Component({
  selector: 'app-mobile-team-list',
  imports: [
    MobilePageComponent, MobileSheetComponent, MobileStateComponent, OwnerStepUpComponent, PendingButtonDirective, SegmentedControlComponent,
    TeamGoalsComponent, TeamPeopleComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-list.html',
  styleUrl: './team-list.scss',
})
export class TeamListComponent {
  readonly tab = input<TeamTab>('people');

  protected readonly team = inject(TeamBriefService);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly connection = inject(MobileConnectionService);
  protected readonly offline = this.connection.offline;
  protected readonly offlineReason = OFFLINE_REASON;
  private readonly route = inject(MobileRouteService);
  protected readonly tabs: readonly SegmentedOption<TeamTab>[] = [
    { value: 'people', label: 'People', testid: 'team-tab-people' }, { value: 'goals', label: 'Goals', testid: 'team-tab-goals' },
  ];
  private readonly factorSheet = viewChild<MobileSheetComponent>('factorSheet');

  protected readonly busy = signal(false);
  /** The renewal the second factor confirms; the sheet is open while it is set. */
  protected readonly factor = signal<StepUpTarget | null>(null);
  protected readonly message = signal<string | null>(null);
  protected readonly renewed = signal(false);

  protected readonly lead = computed(() => {
    const brief = this.team.brief();
    return !brief ? null : this.tab() === 'goals' ? goalsLead(brief) : teamLead(brief);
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

  constructor() {
    this.connection.describe(this.team.pageState);
    this.connection.onReturn(() => void this.team.load());
    void this.team.load();
  }

  /** A tab takes the place of the other one, so Back leaves the page. */
  protected show(tab: TeamTab): void {
    this.route.replace('team', tab === 'goals' ? [TEAM_GOALS_TAB] : []);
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

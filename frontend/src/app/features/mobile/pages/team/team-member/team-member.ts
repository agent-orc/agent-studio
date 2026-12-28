import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { studioProjectSlug } from '../../../../../core/navigation/studio-project-slug.util';
import { ChatComposerHandoffService } from '../../../../../services/chat-composer-handoff.service';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { budgetPercent, goalState, memberState, nextRunText, roleId, sessionText, stepsText, type TeamMemberDetail } from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService, readFailure } from '../../../services/team-brief.service';
import { TeamResultsComponent } from '../team-results/team-results';

/** One member: what it is there for, what it does now and next, its weekly budget, its last results, its goals and its chat. */
@Component({
  selector: 'app-mobile-team-member',
  imports: [
    MobileFaceComponent, MobileLinkDirective, MobilePageComponent, MobileStateComponent, StatusIndicatorComponent, TeamResultsComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-member.html',
  styleUrl: './team-member.scss',
})
export class TeamMemberComponent {
  readonly memberId = input.required<string>();

  private readonly team = inject(TeamBriefService);
  private readonly route = inject(MobileRouteService);
  private readonly chat = inject(ChatComposerHandoffService);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  protected readonly state = signal<'loading' | 'ready' | 'gone' | 'error' | 'offline'>('loading');
  private readonly detail = signal<TeamMemberDetail | null>(null);
  /** Counts the reads, so a late answer for an earlier member is dropped. */
  private reads = 0;

  protected readonly view = computed(() => {
    const detail = this.detail();
    if (!detail) return null;
    const { member } = detail;
    const budget = budgetPercent(detail);
    return {
      detail, member, face: roleId(member.role), state: memberState(member), next: nextRunText(member, new Date()),
      work: sessionText(member),
      budget, bar: Math.min(100, budget ?? 0), chat: this.readOnly() ? null : detail.chat ?? null,
    };
  });
  /** The goals this member answers for; null when the server does not name who does. */
  protected readonly goals = computed(() => {
    const brief = this.team.brief();
    const goals = brief?.goals.filter(goal => goal.kind === 'goal') ?? [];
    if (!brief || goals.some(goal => !goal.responsible)) return null;
    return goals.filter(goal => goal.responsible!.instanceId === this.memberId())
      .map(goal => ({ goal, state: goalState(goal, brief.team.canRenew), steps: stepsText(goal) }));
  });
  protected readonly title = computed(() => this.view()?.member.name
    ?? this.team.brief()?.members.find(member => member.id === this.memberId())?.name ?? 'Member');

  constructor() {
    effect(() => {
      this.memberId();
      untracked(() => void this.load());
    });
  }

  protected back(): void {
    this.route.up([]);
  }

  /**
   * Opens the Studio chat of the member's project with the member addressed. The
   * browser Back button returns here, and a new tab still starts in the phone view.
   */
  protected write(): void {
    const chat = this.view()?.chat;
    if (!chat) return;
    this.chat.address(chat.handle);
    this.route.openStudio(`#/projects/${studioProjectSlug(chat.projectName)}`);
  }

  protected async load(): Promise<void> {
    const read = ++this.reads;
    this.detail.set(null);
    this.state.set('loading');
    try {
      const detail = await this.team.member(this.memberId());
      if (read !== this.reads) return;
      this.detail.set(detail);
      this.state.set('ready');
    } catch (error: unknown) {
      if (read === this.reads) this.state.set(readFailure(error));
    }
  }
}

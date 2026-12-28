import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DecideListService } from '../../../../decide';
import { GoalResponsibleComponent } from '../../../../goals';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { goalSentence, nextStep } from '../../../models/goal-text';
import { TEAM_GOALS_TAB } from '../../../models/mobile-route';
import { goalSince, goalState, isEnded, limitText, momentText, responsibleOf, stepDate, stepState, type TeamGoalDetail } from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService, readFailure } from '../../../services/team-brief.service';
import { TeamGoalQuestionComponent } from '../team-goal-question/team-goal-question';

/** One goal or limit: where it stands, what happens next, what it waits for, its steps, its latest entries and documents. */
@Component({
  selector: 'app-mobile-team-goal',
  imports: [
    GoalResponsibleComponent, MobileFaceComponent, MobileLinkDirective, MobilePageComponent, MobileStateComponent, StatusIndicatorComponent,
    TeamGoalQuestionComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-goal.html',
  styleUrl: './team-goal.scss',
})
export class TeamGoalComponent {
  readonly project = input.required<string>();
  readonly goalKey = input.required<string>();

  private readonly team = inject(TeamBriefService);
  private readonly route = inject(MobileRouteService);
  private readonly decide = inject(DecideListService);
  protected readonly state = signal<'loading' | 'ready' | 'gone' | 'error' | 'offline'>('loading');
  private readonly detail = signal<TeamGoalDetail | null>(null);
  /** Counts the reads, so a late answer for an earlier goal is dropped. */
  private reads = 0;

  protected readonly view = computed(() => {
    const detail = this.detail();
    if (!detail) return null;
    const { goal } = detail;
    const now = new Date();
    const owner = this.team.brief()?.team.canRenew ?? false;
    const { instanceId } = detail.responsible;
    const { name, role } = responsibleOf(detail.responsible);
    return {
      detail, goal, owner, limit: goal.kind === 'limit', state: goalState(goal, owner), since: goalSince(goal, now),
      limitText: limitText(goal, owner), sentence: goalSentence(goal, owner), next: nextStep(goal, detail.who, owner),
      // The Owner has no page of a member.
      lead: name && instanceId ? { name, role, id: instanceId } : null,
      stepsHeading: goal.steps ? `Steps: ${goal.stepsDone ?? 0} of ${goal.steps} done` : 'Steps',
      stepRows: detail.steps.map((step, index) => ({ index, step, state: stepState(step), date: stepDate(step, now) })),
      journal: detail.journal.map((entry, index) => ({ index, text: entry.text, meta: `${entry.by} · ${momentText(entry.at, now)}` })),
    };
  });
  /** The questions of the goal's document that wait for the person, answered in Decide (AGT-5555). */
  protected readonly decisions = computed(() => {
    const page = this.detail()?.page;
    const items = page ? this.decide.ofDocument(page.project, page.key) : [];
    return items.length === 0 ? null : {
      first: items[0].occurrenceId, text: items.length === 1 ? '1 decision waits for you' : `${items.length} decisions wait for you`,
    };
  });
  protected readonly title = computed(() => this.view()?.goal.title
    ?? this.team.brief()?.goals.find(goal => goal.project === this.project() && goal.key === this.goalKey())?.title ?? 'Goal');

  constructor() {
    effect(() => {
      this.project();
      this.goalKey();
      untracked(() => void this.load());
    });
  }

  /** Before the link opens Decide: the walk there has the decisions of this goal only. */
  protected walkDecisions(): void {
    const page = this.detail()?.page;
    if (page) this.decide.startDocumentWalk(page.project, page.key);
  }

  protected back(): void {
    // An ended goal stands in the archive, not in the tab Goals.
    const goal = this.detail()?.goal;
    this.route.up(goal && isEnded(goal) ? ['archive'] : [TEAM_GOALS_TAB]);
  }

  protected async load(): Promise<void> {
    const read = ++this.reads;
    this.detail.set(null);
    this.state.set('loading');
    void this.decide.load();
    try {
      const detail = await this.team.goal(this.project(), this.goalKey());
      if (read !== this.reads) return;
      this.detail.set(detail);
      this.state.set('ready');
    } catch (error: unknown) {
      if (read === this.reads) this.state.set(readFailure(error));
    }
  }
}

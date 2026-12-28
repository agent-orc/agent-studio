import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DecideListService } from '../../../../decide';
import { GoalResponsibleComponent } from '../../../../goals';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import {
  goalSince, goalState, isEnded, limitText, momentText, stepBar, stepDate, stepState, type TeamGoalDetail,
} from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService, readFailure } from '../../../services/team-brief.service';

/** One goal or limit: where it stands, its steps, what happens next, its latest entries and documents. */
@Component({
  selector: 'app-mobile-team-goal',
  imports: [GoalResponsibleComponent, MobileLinkDirective, MobilePageComponent, MobileStateComponent, StatusIndicatorComponent],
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
    const next = goal.waitsFor ?? goal.next;
    return {
      detail, goal, limit: goal.kind === 'limit', state: goalState(goal, owner), since: goalSince(goal, now), steps: stepBar(goal),
      stepsText: goal.steps ? `${goal.stepsDone ?? 0} of ${goal.steps} steps are done` : 'No steps yet',
      limitText: limitText(goal, owner), next: next ?? null,
      who: !detail.who ? null : detail.who === 'The owner' ? (owner ? 'you' : 'the owner') : detail.who,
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
    // An ended goal stands in the archive, not in the list of the team.
    const goal = this.detail()?.goal;
    this.route.up(goal && isEnded(goal) ? ['archive'] : []);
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

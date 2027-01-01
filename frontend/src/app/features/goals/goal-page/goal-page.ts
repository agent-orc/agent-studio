import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OfflineBannerComponent } from '../../../components/offline-banner/offline-banner.component';
import { goalsRoute, teamHref } from '../../../core/navigation/studio-route';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import type { GoalDecision, GoalStatus, GoalView } from '../../../models/project-goals.model';
import type { TaskInfo } from '../../../models/task.model';
import { AuthService } from '../../../services/auth.service';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { TaskService } from '../../../services/task.service';
import { boardCards, goalCards } from '../goal-cards.model';
import { GoalCardsComponent } from '../goal-cards/goal-cards';
import { GoalCostsComponent } from '../goal-costs/goal-costs';
import { GoalDocumentComponent } from '../goal-document/goal-document';
import { GoalJournalComponent } from '../goal-journal/goal-journal';
import { GoalMilestonesComponent } from '../goal-milestones/goal-milestones';
import { GoalPauseComponent } from '../goal-pause/goal-pause';
import { GoalProblemsComponent } from '../goal-problems/goal-problems';
import { GoalResponsibleComponent } from '../goal-responsible/goal-responsible';
import { GoalTeamComponent } from '../goal-team/goal-team';
import { isArchivedGoal } from '../../../domain/goals/goal-labels';
import {
  archiveReason, computedStatePresentation, criteriaDone, lifecycleLabel, nextMilestone,
} from '../goal-page.model';

/**
 * The page of one goal (AGT-5288, owner decision E8 of 21 December 2026):
 * U1, the header with title, lifecycle, computed state, continues-when,
 * the responsible member (AGT-5559) and the Owner's Start, Pause or Resume; U2, the milestone
 * timeline (AGT-5288); U3, the goal's cards by milestone, and U4, its
 * problems and decisions with hard-limit escalations first (AGT-5289); U5,
 * the journal, U6, the team, and U7, the costs (AGT-5290). The goal's own
 * document stands below the header (AGT-5554), its decisions first (AGT-5555).
 */
@Component({
  selector: 'app-goal-page',
  imports: [
    DatePipe, GoalCardsComponent, GoalCostsComponent, GoalDocumentComponent, GoalJournalComponent, GoalMilestonesComponent,
    GoalPauseComponent, GoalProblemsComponent, GoalResponsibleComponent, GoalTeamComponent, LoadingSurfaceComponent,
    OfflineBannerComponent, StatusIndicatorComponent],
  templateUrl: './goal-page.html',
  styleUrl: './goal-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalPageComponent {
  /** The project as the address names it: registry id, display name or short code. */
  readonly projectId = input.required<string>();
  readonly goalKey = input.required<string>();

  private readonly goals = inject(ProjectGoalsService);
  private readonly auth = inject(AuthService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly board = inject(TaskService);

  readonly goal = signal<GoalView | null>(null);
  readonly loading = signal(false);
  readonly error = signal('');
  readonly status = signal<GoalStatus | null>(null);
  readonly statusFailed = signal(false);
  /** U3: the cards whose goal link names this goal; null while they load. */
  readonly cards = signal<TaskInfo[] | null>(null);
  readonly cardsFailed = signal(false);
  /** U4: the decisions naming this goal; null while they load. */
  readonly decisions = signal<GoalDecision[] | null>(null);
  readonly decisionsFailed = signal(false);
  private request = 0;

  /** Start, Pause, Resume and Bring back are shown to the Owner; the move route refuses all but Start from every other role. */
  readonly isOwner = computed(() => this.auth.status()?.user?.role === 'owner');
  readonly lifecycle = computed(() => { const goal = this.goal(); return goal ? lifecycleLabel(goal.state) : ''; });
  readonly computedState = computed(() => { const state = this.status()?.state; return state ? computedStatePresentation(state) : null; });
  readonly next = computed(() => nextMilestone(this.goal()?.milestones));
  /** AGT-5558: why the goal is in the archive; null for an open goal. */
  readonly archived = computed(() => { const goal = this.goal(); return goal && isArchivedGoal(goal) ? archiveReason(goal) : null; });
  readonly criteriaDone = criteriaDone;
  /** A status from a server before AGT-5283 carries no problem list; it reads as none. */
  readonly problems = computed(() => { const status = this.status(); return status ? status.problems ?? [] : null; });
  readonly listHref = computed(() => teamHref({ kind: 'team', teamMemberId: goalsRoute(this.projectId()) }));

  constructor() {
    effect(() => {
      const project = this.projectId();
      const key = this.goalKey();
      untracked(() => this.load(project, key));
    });
  }

  load(project = this.projectId(), key = this.goalKey()): void {
    const request = ++this.request;
    this.goal.set(null);
    this.status.set(null);
    this.statusFailed.set(false);
    this.loading.set(true);
    this.error.set('');
    this.goals.get(project, key).subscribe({
      next: goal => {
        if (request !== this.request) return;
        this.goal.set(goal);
        this.loading.set(false);
      },
      error: response => {
        if (request !== this.request) return;
        this.loading.set(false);
        this.error.set(response?.status === 404 ? `Goal ${key} was not found.` : 'The goal could not be loaded.');
      },
    });
    this.loadStatus(project, key, request);
    this.loadCards(key, request);
    this.loadDecisions(project, key, request);
  }

  reloadCards(): void { this.loadCards(this.goalKey(), this.request); }

  reloadDecisions(): void { this.loadDecisions(this.projectId(), this.goalKey(), this.request); }

  /** After a move or a chosen member the goal changed, so the computed state is read again. */
  onMoved(goal: GoalView): void {
    if (goal.key !== this.goal()?.key) return;
    this.goal.set(goal);
    this.loadStatus(this.projectId(), goal.key, this.request);
  }

  /** An answer in the goal's document may let the goal continue, so its state and decisions are read again. */
  onAnswered(): void {
    this.loadStatus(this.projectId(), this.goalKey(), this.request);
    this.reloadDecisions();
  }

  openList(event: MouseEvent): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.tabs.open({ kind: 'team', teamMemberId: goalsRoute(this.projectId()), goalKey: this.goalKey() });
  }

  private loadStatus(project: string, key: string, request: number): void {
    this.statusFailed.set(false);
    this.goals.status(project, key).subscribe({
      next: status => { if (request === this.request) this.status.set(status); },
      error: () => { if (request === this.request) { this.status.set(null); this.statusFailed.set(true); } },
    });
  }

  /** The board has no goal filter; the full read is narrowed to the cards whose `goal.key` names this goal. */
  private loadCards(key: string, request: number): void {
    this.cards.set(null);
    this.cardsFailed.set(false);
    this.board.getFullBoard().subscribe({
      next: grouped => { if (request === this.request) this.cards.set(goalCards(boardCards(grouped), key)); },
      error: () => { if (request === this.request) this.cardsFailed.set(true); },
    });
  }

  private loadDecisions(project: string, key: string, request: number): void {
    this.decisions.set(null);
    this.decisionsFailed.set(false);
    this.goals.decisions(project, key).subscribe({
      next: decisions => { if (request === this.request) this.decisions.set(decisions); },
      error: () => { if (request === this.request) this.decisionsFailed.set(true); },
    });
  }
}

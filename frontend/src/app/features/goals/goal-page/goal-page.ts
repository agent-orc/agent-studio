import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OfflineBannerComponent } from '../../../components/offline-banner/offline-banner.component';
import { goalsRoute, teamHref } from '../../../core/navigation/studio-route';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import type { GoalStatus, GoalView } from '../../../models/project-goals.model';
import { AuthService } from '../../../services/auth.service';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { GoalCostsComponent } from '../goal-costs/goal-costs';
import { GoalJournalComponent } from '../goal-journal/goal-journal';
import { GoalMilestonesComponent } from '../goal-milestones/goal-milestones';
import { GoalPauseComponent } from '../goal-pause/goal-pause';
import { GoalTeamComponent } from '../goal-team/goal-team';
import {
  computedStatePresentation, criteriaDone, goalOwnerLabel, goalTeamLeadLabel, lifecycleLabel, nextMilestone,
} from '../goal-page.model';

/**
 * The page of one goal (AGT-5288, owner decision E8 of 21 December 2026):
 * U1, the header with title, lifecycle, computed state, continues-when,
 * owner, team lead and the Owner's Pause or Resume; U2, the milestone
 * timeline (AGT-5288); U5, the journal, U6, the team, and U7, the costs
 * (AGT-5290). U3 and U4 follow in AGT-5289.
 */
@Component({
  selector: 'app-goal-page',
  imports: [
    DatePipe, GoalCostsComponent, GoalJournalComponent, GoalMilestonesComponent, GoalPauseComponent, GoalTeamComponent,
    LoadingSurfaceComponent, OfflineBannerComponent, StatusIndicatorComponent],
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

  readonly goal = signal<GoalView | null>(null);
  readonly loading = signal(false);
  readonly error = signal('');
  readonly status = signal<GoalStatus | null>(null);
  readonly statusFailed = signal(false);
  private request = 0;

  /** Pause and Resume are Owner decisions; the move route refuses every other role. */
  readonly isOwner = computed(() => this.auth.status()?.user?.role === 'owner');
  readonly lifecycle = computed(() => { const goal = this.goal(); return goal ? lifecycleLabel(goal.state) : ''; });
  readonly computedState = computed(() => { const state = this.status()?.state; return state ? computedStatePresentation(state) : null; });
  readonly owner = computed(() => { const goal = this.goal(); return goal ? goalOwnerLabel(goal) : ''; });
  readonly teamLead = computed(() => { const goal = this.goal(); return goal ? goalTeamLeadLabel(goal) : ''; });
  readonly next = computed(() => nextMilestone(this.goal()?.milestones));
  readonly criteriaDone = criteriaDone;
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
  }

  /** After Pause or Resume the stored state changed, so the computed state is read again. */
  onMoved(goal: GoalView): void {
    if (goal.key !== this.goal()?.key) return;
    this.goal.set(goal);
    this.loadStatus(this.projectId(), goal.key, this.request);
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
}

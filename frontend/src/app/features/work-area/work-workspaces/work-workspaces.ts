import { ChangeDetectionStrategy, Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { concatMap, from, map, timer } from 'rxjs';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import { readEachProject, sameProjects } from '../../../core/workspace/per-project-reads';
import { isOpenGoal } from '../../../domain/goals/goal-labels';
import { openDecisionCards } from '../../../models/decision-card-presentation';
import { TaskState, isTerminalTaskState, type RegistryProjectSummary } from '../../../models/task.model';
import { projectWorkTable, sum, withUnloadedCards, type ProjectWorkRow } from '../../../models/work-lanes';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { ShellAccessService } from '../../../services/shell-access.service';
import { TaskService } from '../../../services/task.service';
import { WorkspaceScopeService, scopeGrouped } from '../../../services/workspace-scope.service';

const VISIBLE_PROJECTS = 5;
const COMPLETED_DAYS = 7;

interface GoalFigures { readonly open: number; readonly withProblem: number }

interface WorkspaceGoalScope { readonly id: string; readonly projects: readonly string[] }

/**
 * Every workspace of the registry as a tile (AGT-5561), whatever workspace the
 * header has chosen. The cards come from the unscoped board feed; the goals are
 * read per project, one workspace after the other.
 */
@Component({
  selector: 'app-work-workspaces',
  imports: [DisclosureMarkerComponent, FirstLoadComponent, StatusIndicatorComponent],
  templateUrl: './work-workspaces.html',
  styleUrl: './work-workspaces.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkWorkspacesComponent {
  private readonly tasks = inject(TaskService);
  private readonly lookup = inject(ProjectLookupService);
  private readonly scope = inject(WorkspaceScopeService);
  private readonly goalsService = inject(ProjectGoalsService);
  private readonly tabs = inject(StudioTabStateService);
  /** Only an operator session has the Decisions area. */
  protected readonly operator = inject(ShellAccessService).operator;

  protected readonly registry = this.lookup.registryRead;
  protected readonly board = this.scope.projectBoardRead;
  protected readonly boardKnown = computed(() => this.board.loadedAt() !== null);
  protected readonly completedDays = COMPLETED_DAYS;
  protected readonly visibleProjects = VISIBLE_PROJECTS;
  private readonly expanded = signal<ReadonlySet<string>>(new Set());
  /** Moves the completed window while no card changes. */
  private readonly clock = toSignal(timer(0, 60_000), { initialValue: 0 });

  private readonly workspaces = computed(() => this.lookup.workspaceList().map(workspace => ({
    workspace, projects: workspace.projects.filter(project => !project.archived),
  })));

  /** One row per active project; cards of archived and unregistered projects stay out. */
  private readonly rows = computed(() => {
    this.clock();
    const names = new Set(this.workspaces().flatMap(({ projects }) => projects.map(project => project.displayName)));
    const cards = scopeGrouped(withUnloadedCards(this.tasks.grouped(), this.tasks.boardWindow().laneReferences), names);
    const table = projectWorkTable(cards, [...names], Date.now(), COMPLETED_DAYS);
    return new Map(table.rows.map(row => [row.project, row]));
  });
  private readonly decisions = computed(() => {
    const counts = new Map<string, number>();
    for (const card of openDecisionCards(Object.values(this.tasks.grouped()).flat())) {
      if (!isTerminalTaskState(card.state)) counts.set(card.projectName, (counts.get(card.projectName) ?? 0) + 1);
    }
    return counts;
  });

  /** Goal figures by workspace id: absent while they are read, null when a project's goals could not be read. */
  private readonly goals = signal<ReadonlyMap<string, GoalFigures | null>>(new Map());
  private readonly goalRevision = signal(0);
  private readonly goalScopes = computed<readonly WorkspaceGoalScope[]>(() => this.workspaces()
    .map(({ workspace, projects }) => ({ id: workspace.id, projects: projects.map(project => project.id) })), { equal: sameScopes });

  protected readonly tiles = computed(() => this.workspaces().map(({ workspace, projects }) => {
    const rows = projects.map(project => this.projectRow(project)).sort((a, b) => b.running - a.running);
    return {
      id: workspace.id,
      name: workspace.displayName,
      current: workspace.id === this.scope.workspaceId(),
      projects: rows,
      running: sum(rows.map(row => row.running)),
      review: sum(rows.map(row => row.review)),
      decisions: sum(rows.map(row => row.decisions)),
      escalated: sum(rows.map(row => row.escalated)),
      completed: sum(rows.map(row => row.completed)),
      goals: this.goals().get(workspace.id),
    };
  }));
  /** The sum of the tiles below it. */
  protected readonly totals = computed(() => ({
    running: sum(this.tiles().map(tile => tile.running)),
    review: sum(this.tiles().map(tile => tile.review)),
    decisions: sum(this.tiles().map(tile => tile.decisions)),
    escalated: sum(this.tiles().map(tile => tile.escalated)),
  }));

  constructor() {
    effect(onCleanup => {
      const scopes = this.goalScopes();
      this.goalRevision();
      // A figure already read stays until its new answer; a failed one is read as if for the first time.
      untracked(() => this.goals.update(goals => new Map([...goals].filter(([, figures]) => figures !== null))));
      const subscription = from(scopes).pipe(
        concatMap(({ id, projects }) => readEachProject(projects, project => this.goalsService.list(project)).pipe(
          map(reads => ({ id, reads })))),
      ).subscribe(({ id, reads }) => {
        // A sum without one of its projects would be wrong, so one failed read fails the figure.
        const lists = reads.flatMap(read => read.value ? [read.value.items ?? []] : []);
        const open = lists.flat().filter(isOpenGoal);
        const figures = lists.length < reads.length ? null
          : { open: open.length, withProblem: open.filter(goal => (goal.problemCount ?? 0) > 0).length };
        this.goals.update(goals => new Map(goals).set(id, figures));
      });
      onCleanup(() => subscription.unsubscribe());
    });
  }

  protected isExpanded(workspaceId: string): boolean {
    return this.expanded().has(workspaceId);
  }

  protected toggleProjects(workspaceId: string): void {
    this.expanded.update(current => {
      const next = new Set(current);
      if (!next.delete(workspaceId)) next.add(workspaceId);
      return next;
    });
  }

  protected retryGoals(): void {
    this.goalRevision.update(revision => revision + 1);
  }

  protected openWorkspace(workspaceId: string): void {
    this.scope.select(workspaceId);
    this.tabs.open({ kind: 'welcome' });
  }

  protected openDecisions(workspaceId: string): void {
    this.scope.select(workspaceId);
    this.tabs.open({ kind: 'decision-desk', view: 'needs' });
  }

  /** The shell makes the workspace of an opened project the scope. */
  protected openProject(projectName: string): void {
    this.tabs.open({ kind: 'hub', projectName, section: 'overview' });
  }

  private projectRow({ id, displayName, shortCode }: RegistryProjectSummary) {
    const row = this.rows().get(displayName);
    return {
      id, name: displayName, shortCode,
      running: laneCount(row, TaskState.Progress) + laneCount(row, TaskState.AutoReview),
      review: laneCount(row, TaskState.HumanReview),
      escalated: laneCount(row, TaskState.Escalated),
      completed: row?.completedRecent ?? 0,
      decisions: this.decisions().get(displayName) ?? 0,
    };
  }
}

function laneCount(row: ProjectWorkRow | undefined, state: string): number {
  return row?.summary.lanes.find(lane => lane.state === state)?.count ?? 0;
}

function sameScopes(a: readonly WorkspaceGoalScope[], b: readonly WorkspaceGoalScope[]): boolean {
  return a.length === b.length && a.every((scope, index) => scope.id === b[index].id && sameProjects(scope.projects, b[index].projects));
}

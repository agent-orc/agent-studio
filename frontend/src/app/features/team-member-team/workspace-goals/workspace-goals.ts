import { ChangeDetectionStrategy, Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { DatePipe } from '@angular/common';
import { PaneTabsComponent } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../components/data-grid';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { ReadStatus, combineReads } from '../../../utils/first-load';
import { FilterSelectComponent } from '../../../components/filter-select/filter-select.component';
import { WorkspaceViewComponent } from '../../../components/workspace-view/workspace-view.component';
import { readEachProject, sameProjects, type ProjectRead } from '../../../core/workspace/per-project-reads';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import { GoalResponsibleComponent } from '../../goals';
import { GoalCardComponent } from '../goal-card/goal-card';
import { archivedGoals, archivedResponsible, goalStateLabel, goalStateTone, goalsRoute, healthLabel, healthTone, isArchivedGoal, newestArchivedFirst, openGoals, type GoalList, type GoalView } from '../goals-view/goals.model';

/** One goal of the workspace table. */
interface WorkspaceGoalRow {
  readonly id: string;
  readonly project: string;
  readonly projectId: string;
  readonly workspaceId: string;
  readonly goal: GoalView;
}

/**
 * Goals with All projects chosen (AGT-5116): every goal of the projects in
 * the header workspace in one table, narrowed by the Project filter. The
 * chosen goal shows in the inspector; its project's Goals page (decisions,
 * System Canvas, goal board) opens from there.
 */
@Component({
  selector: 'app-workspace-goals',
  imports: [DataGridComponent, DatePipe, FilterSelectComponent, GoalCardComponent, GoalResponsibleComponent, FirstLoadComponent, GridCellDirective,
    PaneTabsComponent, StatusIndicatorComponent, WorkspaceViewComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-goals.html',
  styleUrl: './workspace-goals.scss',
})
export class WorkspaceGoalsComponent {
  private readonly goals = inject(ProjectGoalsService);
  private readonly tabs = inject(StudioTabStateService);
  protected readonly scope = inject(WorkspaceScopeService);

  readonly reads = signal<readonly ProjectRead<GoalList>[] | null>(null);
  /** The goals of the registry's projects: without either answer there is no "none" (AGT-5403). */
  private readonly goalsRead = new ReadStatus(() => this.reload());
  readonly read = combineReads(this.goalsRead, this.scope.projectsRead);
  readonly project = signal('');
  readonly selectedId = signal<string | null>(null);
  private readonly revision = signal(0);

  private readonly projects = computed(() => this.scope.projects());
  private readonly projectIds = computed(() => this.projects().map(project => project.id), { equal: sameProjects });
  readonly projectOptions = computed(() => this.projects().map(project => ({ value: project.id, label: project.displayName })));
  readonly activeProject = computed(() => this.projectOptions().some(option => option.value === this.project()) ? this.project() : '');
  readonly scopeLabel = computed(() => this.scope.workspace()?.displayName ?? 'all workspaces');
  readonly allRows = computed<WorkspaceGoalRow[]>(() => {
    const projects = new Map(this.projects().map(project => [project.id, project]));
    return (this.reads() ?? []).flatMap(read => {
      const project = projects.get(read.project);
      const items = read.value?.items ?? [];
      return project ? [...openGoals(items), ...archivedGoals(items)].map(goal => ({
        id: `${project.id}:${goal.key}`, project: project.displayName, projectId: project.id, workspaceId: project.workspaceId, goal,
      })) : [];
    });
  });
  readonly activeTab = signal('open');
  private readonly projectRows = computed(() => {
    const project = this.activeProject();
    return project ? this.allRows().filter(row => row.projectId === project) : this.allRows();
  });
  private readonly openRows = computed(() => this.projectRows().filter(row => !isArchivedGoal(row.goal)));
  /** AGT-5558: the ended Outcomes of every project, newest first. */
  private readonly archiveRows = computed(() => this.projectRows().filter(row => isArchivedGoal(row.goal))
    .sort((a, b) => newestArchivedFirst(a.goal, b.goal)));
  readonly rows = computed(() => this.activeTab() === 'archive' ? this.archiveRows() : this.openRows());
  readonly archivedCount = computed(() => this.archiveRows().length);
  readonly viewTabs = computed(() => [
    { id: 'open', label: 'Open', badge: this.openRows().length },
    { id: 'archive', label: 'Archive', badge: this.archivedCount() },
  ]);
  readonly selected = computed<WorkspaceGoalRow | null>(() => this.rows().find(row => row.id === this.selectedId()) ?? this.rows()[0] ?? null);
  readonly failed = computed(() => {
    const names = new Map(this.projects().map(project => [project.id, project.displayName]));
    return (this.reads() ?? []).filter(read => !read.value).map(read => names.get(read.project) ?? read.project);
  });
  /** An empty table is a fact only about the projects that answered. */
  readonly unread = computed(() => (this.reads() ?? []).some(read => !read.value
    && (!this.activeProject() || read.project === this.activeProject())));
  readonly goalProjects = computed(() => new Set(this.allRows().map(row => row.projectId)).size);

  readonly columns = computed(() => this.activeTab() === 'archive' ? this.archiveColumns : this.openColumns);
  private readonly archiveColumns: readonly GridColumn[] = [
    { key: 'goal', header: 'Goal', role: 'identity', width: '40%' },
    { key: 'project', header: 'Project', role: 'summary', width: '18%' },
    { key: 'state', header: 'Result', role: 'state', width: '9rem' },
    { key: 'owner', header: 'Responsible', role: 'meta' },
    { key: 'date', header: 'Date', role: 'meta' },
  ];
  private readonly openColumns: readonly GridColumn[] = [
    { key: 'goal', header: 'Goal', role: 'identity', width: '40%' },
    { key: 'project', header: 'Project', role: 'summary', width: '18%' },
    { key: 'owner', header: 'Responsible', role: 'meta' },
    { key: 'health', header: 'Health', role: 'meta' },
    { key: 'state', header: 'State', role: 'state', width: '9rem' },
  ];
  readonly rowId = (row: WorkspaceGoalRow) => row.id;
  readonly rowLabel = (row: WorkspaceGoalRow) => `${row.goal.key} ${row.goal.title}`;
  readonly rowTestId = () => 'workspace-goal-row';
  /** In the archive a member that left still has a name. */
  readonly responsible = (goal: GoalView) => isArchivedGoal(goal) ? archivedResponsible(goal) : goal.responsible;
  readonly goalStateLabel = goalStateLabel;
  readonly goalStateTone = goalStateTone;
  readonly healthLabel = healthLabel;
  readonly healthTone = healthTone;

  constructor() {
    effect(onCleanup => {
      const ids = this.projectIds();
      this.revision();
      untracked(() => {
        this.reads.set(null);
        this.goalsRead.reset();
        const subscription = readEachProject(ids, id => this.goals.list(id)).subscribe(reads => {
          this.reads.set(reads);
          if (reads.length && reads.every(read => !read.value)) this.goalsRead.fail();
          else this.goalsRead.succeed();
        });
        onCleanup(() => subscription.unsubscribe());
      });
    });
  }

  reload(): void {
    this.revision.update(value => value + 1);
  }

  replaceGoal(projectId: string, goal: GoalView): void {
    // A chosen member moves the goal in the table; the inspector stays on the goal it shows.
    this.selectedId.set(this.selected()?.id ?? null);
    this.reads.update(reads => reads && reads.map(read => read.project === projectId && read.value
      ? { ...read, value: { ...read.value, items: read.value.items.map(item => item.key === goal.key ? { ...item, ...goal } : item) } } : read));
  }

  /** The project's own Goals page, focused on the goal. */
  openInProject(row: WorkspaceGoalRow): void {
    this.tabs.open({ kind: 'team', teamMemberId: goalsRoute(row.projectId), goalKey: row.goal.key, workspaceId: row.workspaceId });
  }
}

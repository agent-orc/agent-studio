import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { catchError, distinctUntilChanged, forkJoin, from, interval, map, mergeMap, of, scan, startWith, switchMap, type ObservedValueOf } from 'rxjs';
import { openDecisionCards } from '../../../models/decision-card-presentation';
import type { ProjectEnvironments } from '../../../models/project-overview.model';
import { isTerminalTaskState, TaskState, type RegistryWorkspaceListItem } from '../../../models/task.model';
import { RECENT_COMPLETED_DAYS, projectWorkTable, sum, type ProjectWorkRow, type ProjectWorkTable } from '../../../models/work-lanes';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';

const PROJECTS_PER_WORKSPACE = 5;

interface PortfolioMetrics {
  tokens: ObservedValueOf<ReturnType<TaskService['getProjectTokenUsageSummary']>> | null;
  operations: ReturnType<typeof operationsStatus>;
}

@Component({
  selector: 'app-work-projects',
  imports: [DecimalPipe, DisclosureMarkerComponent, StatusIndicatorComponent],
  templateUrl: './work-projects.html',
  styleUrl: './work-projects.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkProjectsComponent {
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  readonly openProject = output<string>();
  readonly openBoard = output<void>();

  private readonly tasks = inject(TaskService);
  private readonly lookup = inject(ProjectLookupService);
  /** The header's workspace scope (AGT-5115): only the projects of that workspace. */
  private readonly scope = inject(WorkspaceScopeService);
  private readonly scopedWorkspaces = computed(() => {
    const id = this.scope.workspaceId();
    return id ? this.workspaces().filter(workspace => workspace.id === id) : this.workspaces();
  });
  protected readonly query = signal('');
  protected readonly recentDays = RECENT_COMPLETED_DAYS;
  private readonly expanded = signal<ReadonlySet<string>>(new Set());

  private readonly minute = toSignal(interval(60_000));
  private readonly all = computed(() => {
    // Age the window on idle boards and use the event time between ticks.
    this.minute();
    return projectWorkTable(
      this.scope.grouped(),
      this.lookup.allProjects().filter(project => !project.archived && this.scope.includes(project.displayName))
        .map(project => project.displayName),
      Date.now(),
    );
  });
  protected readonly projectCount = computed(() => this.all().rows.length);
  protected readonly openCount = computed(() => this.all().totals.open);
  protected readonly completedCount = computed(() => this.all().totals.completedRecent);
  protected readonly workspaceName = computed(() => {
    const workspaces = this.scopedWorkspaces();
    return workspaces.length === 1 && this.all().rows.every(row =>
      workspaces[0].projects.some(project => project.displayName === row.project))
      ? workspaces[0].displayName : null;
  });
  private readonly decisions = computed(() => {
    const counts = new Map<string, number>();
    for (const card of openDecisionCards(this.scope.jobs())) {
      if (isTerminalTaskState(card.state)) continue;
      counts.set(card.projectName, (counts.get(card.projectName) ?? 0) + 1);
    }
    return counts;
  });

  private readonly projectNames = computed(() => this.all().rows.map(row => row.project).sort());
  private readonly metrics = toSignal(toObservable(this.projectNames).pipe(
    distinctUntilChanged((left, right) => left.length === right.length && left.every((name, idx) => name === right[idx])),
    switchMap(names => from(names).pipe(
      // Cap the per-project reads and stream each row as it finishes.
      mergeMap(project => forkJoin({
        tokens: this.tasks.getProjectTokenUsageSummary(project).pipe(catchError(() => of(null))),
        operations: this.tasks.getProjectEnvironments(project).pipe(
          map(operationsStatus),
          catchError(() => of({ label: 'Unavailable', attention: false })),
        ),
      }).pipe(map(metrics => ({ project, metrics }))), 4),
      scan((rows, { project, metrics }) => new Map(rows).set(project, metrics), new Map<string, PortfolioMetrics>()),
      startWith(new Map<string, PortfolioMetrics>()),
    )),
  ), { initialValue: new Map<string, PortfolioMetrics>() });

  protected readonly table = computed<ProjectWorkTable>(() => {
    const needle = this.query().trim().toLowerCase();
    const all = this.all();
    if (!needle) return all;
    return filterProjectTable(all, row => {
      const prefix = this.lookup.getProjectDisplay(row.project).shortCode ?? '';
      const operations = this.metrics().get(row.project)?.operations.label ?? '';
      return `${row.project} ${prefix} ${operations}`.toLowerCase().includes(needle);
    });
  });
  protected readonly portfolio = computed(() => {
    const rows = new Map(this.table().rows.map(row => [row.project, row]));
    const workspaces = this.scopedWorkspaces().map(workspace => {
      const projects = workspace.projects.flatMap(project => {
        const row = rows.get(project.displayName);
        if (!row) return [];
        rows.delete(project.displayName);
        return [row];
      });
      return { key: workspace.id, label: workspace.displayName, projects };
    }).filter(workspace => workspace.projects.length > 0);
    if (rows.size) workspaces.push({ key: '', label: 'Projects outside the registry', projects: [...rows.values()] });

    return workspaces.map(({ key, label, projects }) => {
      const cutoff = this.query().trim() ? projects.length : PROJECTS_PER_WORKSPACE;
      const projectRows = projects.map(row => this.portfolioRow(row));
      const further = projectRows.slice(cutoff);
      return {
        key, label, cutoff, rows: projectRows,
        furtherCount: further.length,
        furtherCompleted: sum(further.map(row => row.completedRecent)),
        furtherOpen: sum(further.map(row => row.summary.total)),
        furtherDecisions: sum(further.map(row => row.decisions)),
        furtherEscalated: sum(further.map(row => row.escalated)),
        furtherReview: sum(further.map(row => row.review)),
      };
    });
  });
  protected readonly filteredDecisions = computed(() =>
    sum(this.table().rows.map(row => this.decisions().get(row.project) ?? 0)));

  protected isExpanded(workspace: string): boolean {
    return this.expanded().has(workspace);
  }

  protected toggleWorkspace(workspace: string): void {
    this.expanded.update(current => {
      const next = new Set(current);
      if (next.has(workspace)) next.delete(workspace);
      else next.add(workspace);
      return next;
    });
  }

  private portfolioRow(row: ProjectWorkRow) {
    return {
      ...row,
      identity: this.lookup.getProjectDisplay(row.project),
      decisions: this.decisions().get(row.project) ?? 0,
      metrics: this.metrics().get(row.project),
      escalated: row.summary.lanes.find(lane => lane.state === TaskState.Escalated)?.count ?? 0,
      review: row.summary.lanes.find(lane => lane.state === TaskState.HumanReview)?.count ?? 0,
    };
  }
}

function operationsStatus(value: ProjectEnvironments) {
  const environments = value.environments;
  if (!environments.length) return { label: 'No environments', attention: false };

  const failing = environments.filter(({ health }) => health === 'failed' || health === 'crash-loop').length;
  if (failing) return { label: failing === 1 ? '1 environment needs attention' : `${failing} environments need attention`, attention: true };

  const healthy = environments.filter(({ health }) => health === 'healthy').length;
  return { label: `${healthy} of ${environments.length} healthy`, attention: false };
}

/** Keeps the rows `keep` accepts and recomputes the total row from them (R3). */
export function filterProjectTable(table: ProjectWorkTable, keep: (row: ProjectWorkTable['rows'][number]) => boolean): ProjectWorkTable {
  const rows = table.rows.filter(keep);
  const lanes = table.totals.lanes.map(lane => ({
    ...lane, count: rows.reduce((total, row) => total + (row.summary.lanes.find(entry => entry.state === lane.state)?.count ?? 0), 0),
  }));
  const groups = table.totals.groups.map(group => ({
    ...group, lanes: lanes.filter(lane => lane.group === group.id),
    total: rows.reduce((total, row) => total + (row.summary.groups.find(entry => entry.id === group.id)?.total ?? 0), 0),
  }));
  return {
    rows,
    totals: {
      lanes, groups,
      open: rows.reduce((total, row) => total + row.summary.total, 0),
      completedRecent: rows.reduce((total, row) => total + row.completedRecent, 0),
    },
  };
}

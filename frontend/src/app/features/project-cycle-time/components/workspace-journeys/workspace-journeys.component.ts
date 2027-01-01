import { ChangeDetectionStrategy, Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../components/data-grid';
import { WorkspaceViewComponent } from '../../../../components/workspace-view/workspace-view.component';
import { readEachProject, sameProjects, type ProjectRead } from '../../../../core/workspace/per-project-reads';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import { PageSpeedTableComponent } from '../page-speed-table/page-speed-table.component';
import { CYCLE_TIME_WINDOWS, type CycleTimeWindow, type ProjectCycleTimeResponse } from '../../models/project-cycle-time.model';
import { ProjectCycleTimeService } from '../../services/project-cycle-time.service';
import { formatDuration, windowLabel } from '../project-cycle-time-panel/cycle-time-format';
import { summarizeJourneys } from '../task-journeys/journey-statistics';
import { TaskJourneysComponent } from '../task-journeys/task-journeys.component';

/** One project row under the workspace journeys. */
interface ProjectJourneyRow {
  readonly project: string;
  readonly completed: string;
  readonly median: string;
  readonly failed: boolean;
}

/**
 * Insights with All projects chosen (AGT-5116): the task journeys of every
 * project in the header workspace in one cohort, so the Project and Model
 * filters of the journeys narrow it. Each project's own Insights (throughput,
 * run time, drill-down) opens from the project table below. The speed of the
 * Studio pages belongs to the whole installation and closes the view (AGT-5639).
 */
@Component({
  selector: 'app-workspace-journeys',
  imports: [DataGridComponent, GridCellDirective, PageSpeedTableComponent, SegmentedControlComponent, TaskJourneysComponent, WorkspaceViewComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-journeys.component.html',
  styleUrl: './workspace-journeys.component.scss',
})
export class WorkspaceJourneysComponent {
  private readonly api = inject(ProjectCycleTimeService);
  protected readonly scope = inject(WorkspaceScopeService);
  private readonly tabs = inject(StudioTabStateService);

  readonly windows = CYCLE_TIME_WINDOWS.map(value => ({ value, label: windowLabel(value), testid: 'workspace-journeys-window-' + value }));
  readonly window = signal<CycleTimeWindow>('7d');
  readonly reads = signal<readonly ProjectRead<ProjectCycleTimeResponse>[] | null>(null);
  readonly loading = signal(false);
  private readonly revision = signal(0);

  readonly projectNames = computed(() => this.scope.projects().map(project => project.displayName), { equal: sameProjects });
  readonly scopeLabel = computed(() => this.scope.workspace()?.displayName ?? 'all workspaces');
  /** Every project's journeys in one response, each row naming its project. */
  readonly merged = computed<ProjectCycleTimeResponse | null>(() => mergeJourneys(this.reads() ?? []));
  readonly failed = computed(() => (this.reads() ?? []).filter(read => !read.value).map(read => read.project));
  readonly rows = computed<ProjectJourneyRow[]>(() => (this.reads() ?? []).map(read => {
    const tasks = read.value?.tasks ?? [];
    const median = summarizeJourneys(tasks, 'lead').metric?.median;
    return {
      project: read.project,
      completed: read.value ? String(tasks.length) : '–',
      median: formatDuration(median) ?? '–',
      failed: !read.value,
    };
  }));
  readonly columns: readonly GridColumn[] = [
    { key: 'project', header: 'Project', role: 'identity', width: '40%' },
    { key: 'completed', header: 'Completed journeys', role: 'meta', numeric: true },
    { key: 'median', header: 'Lead time median', role: 'meta', numeric: true },
    { key: 'open', header: 'Open project insights', role: 'actions' },
  ];
  readonly rowId = (row: ProjectJourneyRow) => row.project;
  readonly rowTestId = () => 'workspace-journeys-project';

  constructor() {
    effect(onCleanup => {
      const projects = this.projectNames();
      const window = this.window();
      this.revision();
      untracked(() => {
        this.loading.set(true);
        const subscription = readEachProject(projects, project => this.api.load(project, window, true)).subscribe(reads => {
          this.reads.set(reads);
          this.loading.set(false);
        });
        onCleanup(() => subscription.unsubscribe());
      });
    });
  }

  reload(): void {
    this.revision.update(value => value + 1);
  }

  /** One project's Insights: throughput, run time and the per-card drill-down. */
  openProject(project: string): void {
    this.tabs.open({ kind: 'hub', projectName: project, section: 'cycle-time' });
  }
}

/** The journeys of several projects as one response; stage labels come from the first answer. */
export function mergeJourneys(reads: readonly ProjectRead<ProjectCycleTimeResponse>[]): ProjectCycleTimeResponse | null {
  const answered = reads.filter((read): read is ProjectRead<ProjectCycleTimeResponse> & { value: ProjectCycleTimeResponse } => !!read.value);
  if (!answered.length) return null;
  return {
    ...answered[0].value,
    project: 'All projects',
    projectId: null,
    shortCode: null,
    tasks: answered.flatMap(read => read.value.tasks.map(task => ({ ...task, projectName: read.project }))),
  };
}

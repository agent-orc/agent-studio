import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, forkJoin, map, of, timer } from 'rxjs';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ModelLevelIndicatorComponent } from '../../../components/model-level-indicator/model-level-indicator.component';
import { TaskState, type RegistryWorkspaceListItem, type TaskInfo } from '../../../models/task.model';
import { laneName, laneTone } from '../../../models/lane-presentation';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { ShellAccessService } from '../../../services/shell-access.service';
import { changeActorText, changeKindLabel, changeTime, type ChangeRecordEntry } from '../../../models/change-record';
import {
  RECENT_COMPLETED_DAYS, completedPerDay, laneAge, oldestInLane, openTasksIn, projectWorkTable, sum, sumSentence, summarizeOpenWork,
} from '../../../models/work-lanes';
import { departmentTally, type DepartmentStatusRow } from '../models/department-tally';
import { taskReference } from '../models/task-reference';
import { WorkSumBarComponent } from '../work-sum-bar/work-sum-bar';
import { WorkProjectTableComponent } from '../work-project-table/work-project-table';
import { WorkCapacityComponent } from '../work-capacity/work-capacity';

/**
 * Increment 3 Overview across all projects (AGT-5020): what needs the owner,
 * the open cards as one sum bar by lane, what runs now, completed per day,
 * recent changes, capacity and the projects table with a total row.
 *
 * Every figure is read from an existing API. The prototype tile "Changes in
 * their effect window" has no data source (change records carry no effect
 * window yet), so it is left out.
 */
@Component({
  selector: 'app-work-overview',
  imports: [ModelLevelIndicatorComponent, StatusIndicatorComponent, WorkCapacityComponent, WorkProjectTableComponent, WorkSumBarComponent],
  templateUrl: './work-overview.html',
  styleUrl: './work-overview.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkOverviewComponent {
  /** Registry workspaces, for the department reports of every workspace. */
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  readonly openProject = output<string>();
  readonly openBoard = output<void>();

  private readonly tasks = inject(TaskService);
  private readonly lookup = inject(ProjectLookupService);
  private readonly http = inject(HttpClient);
  protected readonly operator = inject(ShellAccessService).operator;
  /** The needs-you tiles open Decisions; a session without it opens the Taskboard, where the cards are. */
  protected readonly decideHref = computed(() => this.operator() ? '#/decisions' : '#/board');

  /** Ticks once a minute so lane ages and day buckets stay current. */
  private readonly clock = toSignal(timer(0, 60_000).pipe(map(() => Date.now())), { initialValue: Date.now() });
  protected readonly now = computed(() => this.clock());

  protected readonly summary = computed(() => summarizeOpenWork(this.tasks.grouped()));
  protected readonly escalated = computed(() => this.tasks.grouped().escalated ?? []);
  protected readonly humanReview = computed(() => this.tasks.grouped().humanReview ?? []);
  protected readonly oldestEscalated = computed(() => oldestInLane(this.escalated()));
  protected readonly oldestHumanReview = computed(() => oldestInLane(this.humanReview()));
  protected readonly running = computed(() => openTasksIn(this.tasks.grouped(), [TaskState.Progress, TaskState.AutoReview])
    .slice().sort((a, b) => Date.parse(a.enteredLaneAt ?? '') - Date.parse(b.enteredLaneAt ?? '')));
  protected readonly runningLanes = computed(() => this.summary().lanes
    .filter(lane => lane.state === TaskState.Progress || lane.state === TaskState.AutoReview));
  protected readonly groupSum = computed(() => sumSentence(this.summary().groups.map(group => ({ label: group.label, value: group.total }))));
  protected readonly runningSum = computed(() => sumSentence(this.runningLanes().map(lane => ({ label: lane.name, value: lane.count }))));
  protected readonly days = computed(() => completedPerDay(this.tasks.grouped(), this.now()));
  protected readonly daysTotal = computed(() => sum(this.days().map(day => day.count)));
  protected readonly dayMax = computed(() => Math.max(1, ...this.days().map(day => day.count)));
  protected readonly table = computed(() => projectWorkTable(
    this.tasks.grouped(),
    this.lookup.allProjects().filter(project => !project.archived).map(project => project.displayName),
    this.now(),
  ));
  protected readonly projectsWithCards = computed(() => this.table().rows
    .filter(row => row.summary.total > 0 || row.completedRecent > 0).length);
  protected readonly recentDays = RECENT_COMPLETED_DAYS;

  protected readonly changes = signal<readonly ChangeRecordEntry[] | null>(null);
  protected readonly changesFailed = signal(false);
  protected readonly recentChanges = computed(() => (this.changes() ?? []).slice(0, 4));
  protected readonly actor = changeActorText;
  protected readonly kindLabel = changeKindLabel;
  protected readonly changeDate = changeTime;

  private readonly departmentRows = signal<readonly DepartmentStatusRow[] | null>(null);
  protected readonly departments = computed(() => departmentTally(this.departmentRows()));

  protected readonly laneName = laneName;
  protected readonly laneTone = laneTone;
  protected readonly age = laneAge;
  protected readonly reference = taskReference;

  constructor() {
    effect(onCleanup => {
      const request = this.http.get<ChangeRecordEntry[]>('/api/decision-records/changes', { params: { days: 30 } }).subscribe({
        next: entries => { this.changes.set(Array.isArray(entries) ? entries : []); this.changesFailed.set(false); },
        error: () => this.changesFailed.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
    effect(onCleanup => {
      const workspaces = this.workspaces();
      if (!this.operator() || workspaces.length === 0) { this.departmentRows.set(null); return; }
      const request = forkJoin(workspaces.map(workspace => this.http
        .get<DepartmentStatusRow[]>(`/api/workspaces/${encodeURIComponent(workspace.id)}/team-members/departments`)
        .pipe(catchError(() => of(null))))).subscribe(results => {
        const rows = results.filter((rows): rows is DepartmentStatusRow[] => Array.isArray(rows));
        this.departmentRows.set(rows.length ? rows.flat() : null);
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected dayLabel(date: string): string {
    return `${date.slice(8, 10)}.${date.slice(5, 7)}`;
  }

  protected barHeight(count: number): number {
    return Math.max(4, Math.round(count / this.dayMax() * 100));
  }

  protected trackTask(task: TaskInfo): string {
    return task.taskKey;
  }
}

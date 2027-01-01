import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { catchError, forkJoin, map, of, switchMap, timer } from 'rxjs';
import { ReadStatus, firstLoad, type FirstLoadRead } from '../../../utils/first-load';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ModelLevelIndicatorComponent } from '../../../components/model-level-indicator/model-level-indicator.component';
import { TechnicalDetailsComponent } from '../../../components/technical-details/technical-details';
import { TaskState, type RegistryWorkspaceListItem, type TaskInfo } from '../../../models/task.model';
import { laneName, laneTone } from '../../../models/lane-presentation';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { ShellAccessService } from '../../../services/shell-access.service';
import { changeActorText, changeKindLabel, changeTime, type ChangeRecordEntry } from '../../../models/change-record';
import {
  RECENT_COMPLETED_DAYS, completedPerDay, laneAge, oldestInLane, openTasksIn, projectWorkTable, sum, sumSentence, summarizeOpenWork,
} from '../../../models/work-lanes';
import { DEPARTMENT_STATUS, departmentTally, type DepartmentStatusRow, type OverviewDepartment } from '../models/department-tally';
import { taskReference } from '../models/task-reference';
import { WorkSumBarComponent } from '../work-sum-bar/work-sum-bar';
import { WorkProjectTableComponent } from '../work-project-table/work-project-table';
import { WorkCapacityComponent } from '../work-capacity/work-capacity';
import { WorkDepartmentReportsComponent } from '../work-department-reports/work-department-reports';

const RECENT_CHANGE_DAYS = 30;
// Open measurements can run past 60 days. Read the maximum window the list API supports.
const CHANGE_LOOKBACK_DAYS = 3650;
const CHANGE_LIST_LIMIT = 500;
const DAY_MS = 86_400_000;

/** The fields of an attention item (`GET /api/operator/attention`) the Overview reads. */
interface WaitingReason {
  readonly type: string;
  readonly project: string | null;
  readonly cardKey: string | null;
  readonly reason: string;
  readonly plainReason?: string;
}

/** Installation fields from the deploy matrix used by the Overview. */
interface OverviewDeployMatrix {
  readonly projects: readonly { readonly installation?: {
    readonly version: string | null;
    readonly commit: string | null;
    readonly sinceUtc: string | null;
    readonly timeBasis: string | null;
  } | null }[];
}

/**
 * Increment 3 Overview of the header's workspace (AGT-5020, AGT-5115): what needs the owner,
 * the open cards as one sum bar by lane, what runs now, completed per day,
 * recent changes, capacity and the projects table with a total row.
 *
 * The owner can also see measured changes, department health and the current
 * installation release.
 */
@Component({
  selector: 'app-work-overview',
  imports: [AppTooltipDirective, DatePipe, FirstLoadComponent, ModelLevelIndicatorComponent, StatusIndicatorComponent, TechnicalDetailsComponent, WorkCapacityComponent,
    WorkDepartmentReportsComponent, WorkProjectTableComponent, WorkSumBarComponent],
  templateUrl: './work-overview.html',
  styleUrl: './work-overview.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkOverviewComponent {
  /** Registry workspaces, for the department reports of every workspace. */
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  /** AGT-5405: the open items of the attention list, for the reason of the oldest cards. */
  readonly attention = input<readonly WaitingReason[]>([]);
  readonly openProject = output<string>();
  readonly openBoard = output<void>();

  /** The header's workspace scope (AGT-5115): cards, projects and department reports of that workspace. */
  private readonly scope = inject(WorkspaceScopeService);
  private readonly lookup = inject(ProjectLookupService);
  protected readonly scopeName = computed(() => this.scope.workspace()?.displayName ?? 'All workspaces');
  protected readonly scopedWorkspaces = computed(() => {
    const id = this.scope.workspaceId();
    return id ? this.workspaces().filter(workspace => workspace.id === id) : this.workspaces();
  });
  private readonly http = inject(HttpClient);
  protected readonly operator = inject(ShellAccessService).operator;
  /** The needs-you tiles open Decisions; a session without it opens the Taskboard, where the cards are. */
  protected readonly decideHref = computed(() => this.operator() ? '#/decisions' : '#/board');

  /** Ticks once a minute so lane ages and day buckets stay current. */
  private readonly clock = toSignal(timer(0, 60_000).pipe(map(() => Date.now())), { initialValue: Date.now() });
  protected readonly now = computed(() => this.clock());

  /** AGT-5403: what the figures below come from; without an answer the page shows skeletons, not zeros. */
  protected readonly board = this.scope.boardRead;
  protected readonly projectBoard = this.scope.projectBoardRead;
  protected readonly boardKnown = computed(() => this.board.loadedAt() !== null);

  protected readonly summary = computed(() => summarizeOpenWork(this.scope.grouped()));
  protected readonly escalated = computed(() => this.scope.grouped().escalated ?? []);
  protected readonly humanReview = computed(() => this.scope.grouped().humanReview ?? []);
  protected readonly oldestEscalated = computed(() => oldestInLane(this.escalated()));
  protected readonly oldestHumanReview = computed(() => oldestInLane(this.humanReview()));
  /** AGT-5405: why the oldest card of each tile waits, in the words of the attention list. */
  protected readonly escalatedReason = computed(() => this.reasonOf(this.oldestEscalated(), 'escalation.opened'));
  protected readonly reviewReason = computed(() => this.reasonOf(this.oldestHumanReview(), 'human-review.ready'));
  protected readonly running = computed(() => openTasksIn(this.scope.grouped(), [TaskState.Progress, TaskState.AutoReview])
    .slice().sort((a, b) => Date.parse(a.enteredLaneAt ?? '') - Date.parse(b.enteredLaneAt ?? '')));
  protected readonly runningLanes = computed(() => this.summary().lanes
    .filter(lane => lane.state === TaskState.Progress || lane.state === TaskState.AutoReview));
  protected readonly groupSum = computed(() => sumSentence(this.summary().groups.map(group => ({ label: group.label, value: group.total }))));
  protected readonly runningSum = computed(() => sumSentence(this.runningLanes().map(lane => ({ label: lane.name, value: lane.count }))));
  protected readonly days = computed(() => completedPerDay(this.scope.grouped(), this.now()));
  protected readonly daysTotal = computed(() => sum(this.days().map(day => day.count)));
  protected readonly dayMax = computed(() => Math.max(1, ...this.days().map(day => day.count)));
  protected readonly table = computed(() => projectWorkTable(
    this.scope.grouped(),
    this.lookup.allProjects().filter(project => !project.archived && this.scope.includes(project.displayName))
      .map(project => project.displayName),
    this.now(),
  ));
  protected readonly projectsWithCards = computed(() => this.table().rows
    .filter(row => row.summary.total > 0 || row.completedRecent > 0).length);
  protected readonly recentDays = RECENT_COMPLETED_DAYS;

  protected readonly changes = firstLoad(toObservable(this.operator).pipe(
    switchMap(operator => this.http.get<ChangeRecordEntry[]>('/api/decision-records/changes', {
      params: { days: operator ? CHANGE_LOOKBACK_DAYS : RECENT_CHANGE_DAYS },
    })),
    map(entries => Array.isArray(entries) ? entries : []),
  ));
  protected readonly recentChanges = computed(() => {
    const cutoff = this.now() - RECENT_CHANGE_DAYS * DAY_MS;
    return (this.changes.value() ?? []).filter(entry => Date.parse(entry.atUtc) >= cutoff).slice(0, 4);
  });
  protected readonly changesInWindow = computed(() => (this.changes.value() ?? []).filter(({ effect }) =>
    effect?.state === 'measuring' || effect?.state === 'still-measuring').length);
  protected readonly changeReadCapped = computed(() => (this.changes.value()?.length ?? 0) >= CHANGE_LIST_LIMIT);
  protected readonly recentChangeDays = RECENT_CHANGE_DAYS;
  protected readonly actor = changeActorText;
  protected readonly kindLabel = changeKindLabel;
  protected readonly changeDate = changeTime;

  protected readonly departmentReports = signal<{ rows: OverviewDepartment[]; unavailable: string[] } | null>(null);
  private readonly departmentRetry = signal(0);
  private readonly departmentStatusRead = new ReadStatus(() => this.departmentRetry.update(count => count + 1));
  /** Without a workspace to read, the registry answer decides whether there is none. */
  protected readonly departmentsRead = computed<FirstLoadRead>(() =>
    this.scopedWorkspaces().length ? this.departmentStatusRead : this.scope.projectsRead);
  protected readonly departments = computed(() => {
    const reports = this.departmentReports();
    return departmentTally(reports && (reports.rows.length > 0 || !reports.unavailable.length) ? reports.rows : null);
  });
  protected readonly departmentStatus = DEPARTMENT_STATUS;
  protected readonly liveRelease = toSignal(toObservable(this.operator).pipe(
    switchMap(operator => operator ? this.http.get<OverviewDeployMatrix>('/api/deploy/matrix').pipe(
      map(matrix => matrix.projects.find(row => row.installation)?.installation),
      catchError(() => of(null)),
    ) : of(null)),
  ));

  protected readonly laneName = laneName;
  protected readonly laneTone = laneTone;
  protected readonly age = laneAge;
  protected readonly reference = taskReference;

  constructor() {
    effect(onCleanup => {
      const workspaces = this.scopedWorkspaces();
      this.departmentRetry();
      this.departmentReports.set(null);
      this.departmentStatusRead.reset();
      if (!this.operator() || !workspaces.length) return;
      const request = forkJoin(workspaces.map(workspace => this.http
        .get<DepartmentStatusRow[]>(`/api/workspaces/${encodeURIComponent(workspace.id)}/team-members/departments`)
        .pipe(map(rows => ({ workspace, rows: Array.isArray(rows) ? rows : null })),
          catchError(() => of({ workspace, rows: null }))))).subscribe(results => {
        const rows = results.flatMap(({ workspace, rows }) => (rows ?? []).map(row => ({
          ...row,
          key: workspace.id + ':' + row.instanceId,
          projectName: workspace.projects.find(project => project.id === row.projectId)?.displayName ?? row.projectId,
        })));
        const unavailable = results.filter(result => result.rows === null).map(result => result.workspace.displayName);
        this.departmentReports.set({ rows, unavailable });
        if (unavailable.length === workspaces.length) this.departmentStatusRead.fail();
        else this.departmentStatusRead.succeed();
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  private reasonOf(task: TaskInfo | null | undefined, type: string): { text: string; stored: string; card: TaskInfo | null } | null {
    if (!task || !this.boardKnown()) return null;
    const item = this.attention().find(entry => entry.type === type
      && entry.cardKey === (task.key ?? task.id) && entry.project === task.projectName);
    if (item) return { text: item.plainReason ?? item.reason, stored: item.reason, card: null };
    // Without access to the attention list the board card still has its own text.
    const stored = type === 'escalation.opened' ? task.parkedBlocker?.reason ?? '' : '';
    const text = (type === 'escalation.opened' ? task.plainReason : task.shortVersion) ?? stored;
    return text ? { text, stored, card: stored ? task : null } : null;
  }

  /** A failed tile holds its "Try again" button, so it is not a link then. */
  protected linkUnlessFailed(read: FirstLoadRead, href: string): string | null {
    return read.state() === 'failed' ? null : href;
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

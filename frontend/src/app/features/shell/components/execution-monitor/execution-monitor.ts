import { DatePipe, DecimalPipe, DOCUMENT } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, computed, inject, signal } from '@angular/core';
import { forkJoin } from 'rxjs';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { TaskState } from '../../../../models/task.model';
import { laneName } from '../../../../models/lane-presentation';
import { CLAUDE_CAP_HEADLINE } from '../../../../models/ready-wait-reason';
import { executionHostRoute } from '../../../../models/remedy-action.model';
import { NowTickService } from '../../../../services/now-tick.service';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { taskPanePath } from '../../../../core/navigation/task-detail-pane';
import { ExecutionWeeklyQuotaComponent } from '../execution-weekly-quota/execution-weekly-quota';
import { pollExecutionEvidence, readExecutionEvidence } from '../../services/execution-evidence-poll';
import { executionMachines, type ExecutionSnapshot, type QueueEvidence, type Machine } from './execution-monitor.model';

const EXECUTION_REFRESH_MS = 30_000;

const QUEUE_CAUSES: Readonly<Record<string, string>> = {
  dependency: 'Waiting for dependencies to integrate',
  'dependency-cycle': 'Dependency cycle',
  'unclaimable-plan-requirements': 'Required capability refused',
  'quota-deferred': 'Waiting for quota',
  'claude-parallel-cap': CLAUDE_CAP_HEADLINE,
};

const COVERAGE_LABELS: Readonly<Partial<Record<string, string>>> = {
  'all-eligible-hosts-refused': 'All eligible hosts refused',
  'one-host-refused': 'One host refused',
  'some-hosts-refused': 'Some hosts refused',
  'incomplete-observations': 'Incomplete observations',
  'no-current-refusals': 'No current host-wide refusal',
};

@Component({
  selector: 'app-execution-monitor',
  standalone: true,
  imports: [DatePipe, DecimalPipe, LoadingSurfaceComponent, ExecutionWeeklyQuotaComponent],
  templateUrl: './execution-monitor.html',
  styleUrl: './execution-monitor.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ExecutionMonitorComponent {
  private readonly http = inject(HttpClient);
  private readonly document = inject(DOCUMENT);
  private readonly destroy = inject(DestroyRef);
  private readonly element: HTMLElement = inject(ElementRef).nativeElement;
  readonly now = inject(NowTickService).now;

  readonly loading = signal(true);
  readonly capacityFailed = signal(false);
  readonly queueFailed = signal(false);
  readonly execution = signal<ExecutionSnapshot | null>(null);
  readonly queue = signal<QueueEvidence | null>(null);
  readonly machines = computed(() => executionMachines(this.execution()));
  readonly reviewWaiting = computed(() => this.queue()?.waitingWork.filter(row => row.lane === TaskState.AutoReview) ?? []);
  readonly unclaimable = computed(() => this.reviewWaiting().filter(row => row.refusals.length > 0));
  readonly gap = computed(() => {
    const episodes = this.queue()?.stallEpisodes.filter(row => row.attemptId && row.state) ?? [];
    return episodes.find(row => row.state === 'open') ?? episodes[0];
  });
  readonly lane = laneName;
  readonly coverage = COVERAGE_LABELS;

  constructor() {
    pollExecutionEvidence(this.document, this.destroy, EXECUTION_REFRESH_MS, () => forkJoin({
      capacity: readExecutionEvidence(this.http.get<ExecutionSnapshot>('/api/v1/operations/structure/execution')),
      queue: readExecutionEvidence(this.http.get<QueueEvidence>('/api/watcher/queue-evidence', { params: { limit: 50, includeRounds: true } })),
    })).subscribe(({ capacity, queue }) => {
      if (capacity.value) this.execution.set(capacity.value);
      if (queue.value) this.queue.set(queue.value);
      this.capacityFailed.set(capacity.failed);
      this.queueFailed.set(queue.failed);
      this.loading.set(false);
    });
  }

  jump(section: string): void {
    const heading = this.element.querySelector<HTMLElement>('#' + section);
    heading?.focus({ preventScroll: true });
    heading?.scrollIntoView({ block: 'start' });
  }

  href(route: string): string {
    return withRouteSegment(this.document.location.hash, route);
  }

  /** A run or a pipeline step opens the card's Activity tab on it (AGT-5021). */
  card(key: string, attempt?: string | null, step?: string): string {
    const params = new URLSearchParams();
    if (step) params.set('focus', 'step:' + step);
    else if (attempt) params.set('focus', 'run:' + attempt);
    const query = params.toString();
    return this.href(taskPanePath(key, query ? 'activity' : null) + (query ? '?' + query : ''));
  }

  host(id: string, capability?: string): string {
    return this.href(executionHostRoute(id, capability));
  }

  age(start: string | null, end: string | undefined | null): string {
    const elapsed = start && end ? Date.parse(end) - Date.parse(start) : NaN;
    if (!Number.isFinite(elapsed) || elapsed < 0) return 'Age unknown';
    const minutes = Math.floor(elapsed / 60_000);
    return minutes === 0 ? '<1 min' : `${minutes} min`;
  }

  workloadState(workloads: ExecutionSnapshot['currentWorkloads'] | undefined): string {
    if (workloads && workloads.sample.observedBy === 'execution authority' && this.stale(workloads.sample.freshUntil)) return 'Executor work stale.';
    return 'Executor work unavailable.';
  }

  currentWork(work: Machine['executors'][number]['work']) {
    return work.filter(item => !this.stale(item.sample.freshUntil));
  }

  stale(freshUntil: string): boolean {
    return Date.parse(freshUntil) <= this.now();
  }

  cause(code: string | null): string {
    return code ? QUEUE_CAUSES[code] ?? code : 'Cause unknown';
  }

  repairAction(action: string): string {
    if (action === 'review_claim_pause_scoped') return 'Scoped review claim pause';
    if (action === 'restart-service') return 'Service restart';
    return action;
  }
}

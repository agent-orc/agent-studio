import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ReviewCapabilityBlockersComponent } from '../../../../components/review-capability-blockers/review-capability-blockers';
import { IsolatedTestsComponent } from '../isolated-tests/isolated-tests';
import { historyRunStateTone } from '../../state/deploy-status-tone';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DatePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, ElementRef, HostListener, computed, effect, inject, input, output, signal, viewChildren, type WritableSignal } from '@angular/core';
import { take } from 'rxjs';
import { hostStateLabel, hostStateTone, metric, ratio, type IntegrationConflictReservation, type OperationsLogResult, type OperationsTrace, type OperationsSpan, type ProjectOperations } from './project-operations.model';
import { OperationsTrendComponent } from '../operations-trend/operations-trend';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import type { PostMergeCoverage, ProjectTesting } from '../../../../models/task.model';

interface AfterMergeRun {
  id: string;
  kind: 'window' | 'nightly';
  status: string;
  tipSha: string;
  startedAtUtc: string;
  executionHost: string | null;
}

@Component({
  selector: 'app-project-operations', standalone: true, imports: [AppTooltipDirective, IsolatedTestsComponent, StatusIndicatorComponent, DatePipe, OperationsTrendComponent, LoadingSurfaceComponent, PendingButtonDirective, ReviewCapabilityBlockersComponent],
  templateUrl: './project-operations.html', styleUrl: './project-operations.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProjectOperationsComponent {
  readonly markerTone = historyRunStateTone;
  private readonly http = inject(HttpClient);
  private readGeneration = 0;
  private logGeneration = 0;
  private traceGeneration = 0;
  private coverageGeneration = 0;
  readonly projectName = input.required<string>();
  readonly openRelease = output<string>();
  readonly openCard = output<string>();
  readonly snapshot = signal<ProjectOperations | null>(null);
  /** AGT-3965: a fast or balanced project whose develop moved without a post-merge run says so here. */
  readonly postMergeCoverage = signal<PostMergeCoverage | null>(null);
  readonly error = signal<string | null>(null);
  readonly afterMergeRuns = signal<AfterMergeRun[]>([]);
  readonly afterMergeError = signal(false);
  /** AGT-5584: the run that a link names with `run=`, for example from a missed fault on Improvements. */
  readonly linkedRun = signal<string | null>(null);
  readonly linkedRunMissing = computed(() => {
    const id = this.linkedRun();
    return id !== null && this.afterMergeRuns().length > 0 && !this.afterMergeRuns().some(run => run.id === id);
  });
  /** The link already scrolled to; a refresh of the list must not move the page again. */
  private scrolledRun: string | null = null;
  private readonly runRows = viewChildren<ElementRef<HTMLElement>>('runRow');
  readonly conflictReservations = signal<readonly IntegrationConflictReservation[]>([]);
  readonly pendingWindow = signal<{ starved: boolean; openedAtUtc: string; admissionReason: string } | null>(null);
  readonly selectedEnvironment = signal('');
  readonly since = signal('');
  readonly until = signal('');
  readonly level = signal('');
  readonly release = signal('');
  readonly searchText = signal('');
  readonly logs = signal<OperationsLogResult | null>(null);
  readonly logError = signal<string | null>(null);
  readonly traces = signal<OperationsTrace[] | null>(null);
  readonly spans = signal<OperationsSpan[] | null>(null);
  readonly selectedTraceId = signal<string | null>(null);
  readonly traceError = signal<string | null>(null);
  readonly loading = signal(false);
  readonly logLoading = signal(false);
  readonly telemetryAvailable = computed(() => this.snapshot()?.environments.some(row => row.telemetryAvailable) ?? false);
  readonly metric = metric;
  readonly ratio = ratio;
  readonly hostStateLabel = hostStateLabel;
  readonly hostStateTone = hostStateTone;
  readonly projectSlug = computed(() => studioProjectSlug(this.projectName()));

  @HostListener('window:hashchange') onHashChange(): void { this.applyIncidentWindow(); }

  private applyIncidentWindow(): void {
    const query = window.location.hash.split('?')[1] ?? '';
    const params = new URLSearchParams(query);
    this.scrolledRun = null;
    this.linkedRun.set(params.get('view') === 'operations' ? params.get('run') : null);
    if (params.get('view') !== 'operations' || !params.get('environmentId') || !params.get('since')) return;
    const since = new Date(params.get('since')!);
    if (Number.isNaN(since.getTime())) return;
    this.selectedEnvironment.set(params.get('environmentId')!);
    this.since.set(new Date(since.getTime() - since.getTimezoneOffset() * 60_000).toISOString().slice(0, 16));
    this.until.set('');
    if (this.snapshot()) this.search();
  }

  constructor() {
    this.applyIncidentWindow();
    effect(() => this.load(this.projectName()));
    effect(() => {
      const id = this.linkedRun();
      const row = this.runRows().find(item => item.nativeElement.dataset['run'] === id)?.nativeElement;
      if (!row || this.scrolledRun === id) return;
      this.scrolledRun = id;
      row.scrollIntoView?.({ block: 'center' });
    });
  }

  load(project: string): void {
    this.loadCoverage(project);
    const generation = ++this.readGeneration;
    this.conflictReservations.set([]);
    this.http.get<{ integrationConflictReservations?: readonly IntegrationConflictReservation[] }>(
      `/api/projects/${encodeURIComponent(project)}/pipeline-health`).pipe(take(1)).subscribe({
      next: value => {
        if (generation === this.readGeneration) this.conflictReservations.set(value.integrationConflictReservations ?? []);
      },
      error: () => { /* Keep Operations available when pipeline health cannot be read. */ },
    });
    this.pendingWindow.set(null);
    this.http.get<{ project: string; pendingWindow?: { starved: boolean; openedAtUtc: string; admissionReason: string } }[]>(
      '/api/develop-states').pipe(take(1)).subscribe({
      next: rows => { if (generation === this.readGeneration)
        this.pendingWindow.set(rows.find(row => row.project === project)?.pendingWindow ?? null); },
      error: () => { /* Keep the application Operations snapshot available during a state read failure. */ },
    });
    this.afterMergeRuns.set([]);
    this.afterMergeError.set(false);
    this.http.get<AfterMergeRun[]>(`/api/projects/${encodeURIComponent(project)}/post-merge-runs`).pipe(take(1)).subscribe({
      next: runs => { if (generation === this.readGeneration) this.afterMergeRuns.set(runs); },
      error: () => { if (generation === this.readGeneration) this.afterMergeError.set(true); },
    });
    ++this.logGeneration;
    ++this.traceGeneration;
    this.snapshot.set(null); this.logs.set(null); this.error.set(null); this.release.set('');
    this.traces.set(null); this.spans.set(null); this.selectedTraceId.set(null); this.traceError.set(null);
    this.logLoading.set(false);
    this.loading.set(true);
    this.http.get<ProjectOperations>(`/api/projects/${encodeURIComponent(project)}/deploy/operations`).pipe(take(1)).subscribe({
      next: value => {
        if (generation !== this.readGeneration) return;
        this.snapshot.set(value); this.error.set(null); this.loading.set(false);
        if (!value.environments.some(item => item.environment.id === this.selectedEnvironment()))
          this.selectedEnvironment.set(value.environments[0]?.environment.id ?? '');
        this.applyIncidentWindow();
      },
      error: (failure: HttpErrorResponse) => { if (generation === this.readGeneration) {
        this.loading.set(false);
        this.error.set(failure.status === 503 ? 'Operations telemetry store read failed.' : 'Operations data could not be loaded.');
      } },
    });
  }

  private loadCoverage(project: string): void {
    const generation = ++this.coverageGeneration;
    this.postMergeCoverage.set(null);
    this.http.get<ProjectTesting>(`/api/projects/${encodeURIComponent(project)}/testing`).pipe(take(1)).subscribe({
      next: value => { if (generation === this.coverageGeneration) this.postMergeCoverage.set(value.postMergeCoverage ?? null); },
      // The operations read stays usable; the settings page names the strategy.
      error: () => { if (generation === this.coverageGeneration) this.postMergeCoverage.set(null); },
    });
  }

  changeFilter(filter: WritableSignal<string>, value: string): void {
    if (filter() === value) return;
    filter.set(value);
    ++this.logGeneration;
    ++this.traceGeneration;
    this.logs.set(null);
    this.logError.set(null);
    this.traces.set(null); this.spans.set(null); this.selectedTraceId.set(null);
    this.logLoading.set(false);
  }

  search(append = false): void {
    const environmentId = this.selectedEnvironment();
    if (!environmentId) return;
    const previous = append ? this.logs() : null;
    if (append && !previous?.nextCursor) return;
    const generation = ++this.logGeneration;
    if (!append) this.logs.set(null);
    this.logError.set(null);
    this.logLoading.set(true);
    const params: Record<string, string> = { environmentId };
    if (append && previous?.nextCursor) params['cursor'] = previous.nextCursor;
    if (this.since()) params['since'] = new Date(this.since()).toISOString();
    if (this.until()) params['until'] = new Date(this.until()).toISOString();
    if (this.level()) params['level'] = this.level();
    if (this.release()) params['releaseId'] = this.release();
    if (this.searchText()) params['text'] = this.searchText();
    this.http.get<OperationsLogResult>(`/api/projects/${encodeURIComponent(this.projectName())}/deploy/operations/logs`,
      { params }).pipe(take(1)).subscribe({
      next: value => {
        if (generation === this.logGeneration) {
          this.logs.set(append && previous ? { ...value, lines: [...previous.lines, ...value.lines] } : value);
          this.logError.set(null); this.logLoading.set(false);
        }
      },
      error: (failure: HttpErrorResponse) => {
        if (generation === this.logGeneration) {
          this.logLoading.set(false);
          this.logError.set(failure.status === 503 ? 'Operations telemetry store read failed.' : 'Log search could not be completed.');
        }
      },
    });
  }

  searchTraces(): void {
    const environment = this.selectedEnvironment();
    if (!environment) return;
    const generation = ++this.traceGeneration;
    const params: Record<string, string> = {};
    if (this.since()) params['from'] = new Date(this.since()).toISOString();
    if (this.until()) params['to'] = new Date(this.until()).toISOString();
    this.traces.set(null); this.traceError.set(null); this.spans.set(null); this.selectedTraceId.set(null);
    this.http.get<OperationsTrace[]>(this.traceBase(environment) + '/traces', { params }).pipe(take(1)).subscribe({
      next: traces => { if (generation === this.traceGeneration) this.traces.set(traces); },
      error: () => { if (generation === this.traceGeneration) this.traceError.set('Trace search could not be completed.'); },
    });
  }

  openTrace(traceId: string): void {
    const environment = this.selectedEnvironment();
    if (!environment) return;
    const generation = ++this.traceGeneration;
    this.selectedTraceId.set(traceId); this.spans.set(null); this.traceError.set(null);
    this.http.get<OperationsSpan[]>(this.traceBase(environment) + '/traces/' + encodeURIComponent(traceId))
      .pipe(take(1)).subscribe({
        next: spans => { if (generation === this.traceGeneration) this.spans.set(spans); },
        error: () => { if (generation === this.traceGeneration) this.traceError.set('Trace could not be loaded.'); },
      });
  }

  spanOffset(span: OperationsSpan): number {
    const rows = this.spans() ?? [];
    const first = Math.min(...rows.map(row => Date.parse(row.startedAt)));
    const total = Math.max(...rows.map(row => Date.parse(row.startedAt) + row.durationMs)) - first;
    return total > 0 ? Math.max(0, (Date.parse(span.startedAt) - first) / total * 100) : 0;
  }

  spanWidth(span: OperationsSpan): number {
    const rows = this.spans() ?? [];
    const first = Math.min(...rows.map(row => Date.parse(row.startedAt)));
    const total = Math.max(...rows.map(row => Date.parse(row.startedAt) + row.durationMs)) - first;
    return total > 0 ? Math.max(0.5, span.durationMs / total * 100) : 100;
  }

  private traceBase(environment: string): string {
    return `/api/projects/${encodeURIComponent(this.projectName())}/environments/${encodeURIComponent(environment)}/telemetry`;
  }
}

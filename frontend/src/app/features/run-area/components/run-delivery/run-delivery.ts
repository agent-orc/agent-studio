import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { EMPTY, catchError, of, startWith, switchMap } from 'rxjs';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import { FirstLoadComponent } from '../../../../components/first-load/first-load';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  buildToHostSeconds, deployNumber, environmentRows, formatSeconds, formatUtc, installationEnvironments,
  liveDeploy, median, recordSeconds, shortSha, studioInstallation, type EnvironmentRow,
} from '../../models/run-figures';
import { combineReads, firstLoad, settledBy } from '../../../../utils/first-load';
import type { RunDeployRecord, RunMatrix } from '../../models/run-sources';
import { RunDeployFlowComponent } from '../run-deploy-flow/run-deploy-flow';
import { deployRecordsInWindow, recentDeployRecords } from '../../models/run-deploy-records';

const HEALTH_TONE: Record<EnvironmentRow['health'], StatusTone> = { healthy: 'success', unhealthy: 'danger', unknown: 'neutral' };
const HEALTH_LABEL: Record<EnvironmentRow['health'], string> = { healthy: 'Healthy', unhealthy: 'Unhealthy', unknown: 'Unknown' };
const OUTCOME_TONE: Record<string, StatusTone> = { succeeded: 'success', failed: 'danger', 'rolled-back': 'danger', 'stopped-before-switch': 'warning', partial: 'warning' };
const OUTCOME_LABEL: Record<string, string> = {
  succeeded: 'Succeeded', failed: 'Failed', 'rolled-back': 'Rolled back', 'stopped-before-switch': 'Stopped before switch', partial: 'Partial',
};

interface DeliveryRunbook {
  readonly name: string;
  readonly steps: readonly string[];
  readonly environments: readonly string[];
}

/**
 * Increment 3 Delivery page (AGT-5023): Environments from the deploy matrix
 * (`GET /api/deploy/matrix`), and the deploy flow and history from the deploy
 * records (`GET /api/operations/deploy-records`, the newest 25).
 */
@Component({
  selector: 'app-run-delivery',
  imports: [FirstLoadComponent, RunDeployFlowComponent, StatusIndicatorComponent],
  templateUrl: './run-delivery.html',
  styleUrl: './run-delivery.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunDeliveryComponent {
  readonly view = input.required<'environments' | 'flow' | 'history' | 'runbooks'>();

  private readonly http = inject(HttpClient);
  /** AGT-5115: project environments and runbooks of the header's workspace; deploy history spans the installation. */
  private readonly scope = inject(WorkspaceScopeService);
  protected readonly matrix = firstLoad(this.http.get<RunMatrix>('/api/deploy/matrix'));
  protected readonly recordPage = firstLoad(recentDeployRecords(this.http));
  /** The deploy number comes from the records; without them the tile names the version. */
  protected readonly productionRead = settledBy(this.matrix, this.recordPage);

  protected readonly production = computed(() => studioInstallation(this.matrix.value()));
  protected readonly environments = computed(() => environmentRows(this.matrix.value())
    .filter(row => this.scope.includes(row.project)));
  protected readonly installationRows = computed(() => installationEnvironments(this.production()?.installation));
  protected readonly productionNumber = computed(() => deployNumber(liveDeploy(this.production()?.installation, this.records())));
  private readonly windowPage = computed(() => this.view() === 'environments' ? this.recordPage.value() : null);
  protected readonly windowCount = firstLoad(toObservable(this.windowPage).pipe(
    switchMap(page => page ? deployRecordsInWindow(this.http, page) : EMPTY),
  ));
  protected readonly windowRead = combineReads(this.recordPage, this.windowCount);

  protected readonly projects = computed(() => (this.matrix.value()?.projects ?? [])
    .filter(row => this.scope.includes(row.projectId)));
  protected readonly selectedProject = signal('');
  protected readonly runbookProject = computed(() => this.view() === 'runbooks'
    ? this.projects().find(row => row.projectId === this.selectedProject())?.projectId
      || this.projects().find(row => row.projectId === this.production()?.project)?.projectId
      || this.projects()[0]?.projectId || '' : '');
  protected readonly runbookList = toSignal(toObservable(this.runbookProject).pipe(
    switchMap(project => project
      ? this.http.get<DeliveryRunbook[]>(`/api/projects/${encodeURIComponent(project)}/deploy/runbooks`).pipe(
        startWith(null), catchError(() => of('failed' as const)),
      )
      : of(null)),
  ), { initialValue: null });
  protected readonly projectSlug = studioProjectSlug;
  protected readonly records = computed<readonly RunDeployRecord[]>(() => (this.recordPage.value()?.items ?? []).slice()
    .sort((a, b) => Date.parse(b.startedAtUtc) - Date.parse(a.startedAtUtc)));
  protected readonly installationRecords = computed(() => this.records().filter(record => !record.project));
  protected readonly recordTotal = computed(() => this.recordPage.value()?.total ?? 0);
  protected readonly outages = computed(() => this.records().filter(record => !record.project && typeof record.outageSeconds === 'number'));
  protected readonly medianOutage = computed(() => median(this.outages().map(record => record.outageSeconds)));
  protected readonly installDurations = computed(() => this.records().filter(record => !record.project).map(buildToHostSeconds).filter((value): value is number => value !== null));
  protected readonly medianInstallDuration = computed(() => median(this.installDurations()));

  protected readonly utc = formatUtc;
  protected readonly sha = shortSha;
  protected readonly seconds = formatSeconds;
  protected readonly healthTone = (health: EnvironmentRow['health']) => HEALTH_TONE[health];
  protected readonly healthLabel = (health: EnvironmentRow['health']) => HEALTH_LABEL[health];

  protected outcomeTone(outcome: string | null): StatusTone {
    return (outcome && OUTCOME_TONE[outcome]) || 'running';
  }

  protected outcomeLabel(outcome: string | null): string {
    return (outcome && OUTCOME_LABEL[outcome]) || (outcome ? outcome : 'Running');
  }

  protected length(record: RunDeployRecord): string {
    const value = recordSeconds(record);
    return value === null ? '—' : formatSeconds(value);
  }
}

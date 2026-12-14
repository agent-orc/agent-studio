import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  environmentRows, formatSeconds, formatUtc, median, recordSeconds, shortSha, studioInstallation, type EnvironmentRow,
} from '../../models/run-figures';
import { readValue, runRead } from '../../models/run-read';
import type { RunDeployRecord, RunDeployRecordPage, RunMatrix } from '../../models/run-sources';
import { RunDeployFlowComponent } from '../run-deploy-flow/run-deploy-flow';
import { RunMissingComponent, type RunMissingSource } from '../run-missing/run-missing';

const HEALTH_TONE: Record<EnvironmentRow['health'], StatusTone> = { healthy: 'success', unhealthy: 'danger', unknown: 'neutral' };
const HEALTH_LABEL: Record<EnvironmentRow['health'], string> = { healthy: 'Healthy', unhealthy: 'Unhealthy', unknown: 'Unknown' };
const OUTCOME_TONE: Record<string, StatusTone> = { succeeded: 'success', 'rolled-back': 'danger', 'stopped-before-switch': 'warning', partial: 'warning' };
const OUTCOME_LABEL: Record<string, string> = {
  succeeded: 'Succeeded', 'rolled-back': 'Rolled back', 'stopped-before-switch': 'Stopped before switch', partial: 'Partial',
};

const MISSING: readonly RunMissingSource[] = [
  { part: 'Rollout waves', missing: 'No API plans or reports staged rollout waves.' },
  { part: 'Runbooks', missing: 'No API indexes runbooks; they stay in the project wiki.' },
];

/**
 * Increment 3 Delivery page (AGT-5023): Environments from the deploy matrix
 * (`GET /api/deploy/matrix`), and the deploy flow and history from the deploy
 * records (`GET /api/operations/deploy-records`, the newest 25).
 */
@Component({
  selector: 'app-run-delivery',
  imports: [RunDeployFlowComponent, RunMissingComponent, StatusIndicatorComponent],
  templateUrl: './run-delivery.html',
  styleUrl: './run-delivery.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunDeliveryComponent {
  readonly view = input.required<'environments' | 'flow' | 'history'>();

  private readonly http = inject(HttpClient);
  protected readonly matrix = runRead(this.http.get<RunMatrix>('/api/deploy/matrix'));
  protected readonly recordPage = runRead(this.http.get<RunDeployRecordPage>('/api/operations/deploy-records', { params: { offset: 0, limit: 25 } }));

  protected readonly production = computed(() => studioInstallation(readValue(this.matrix())));
  protected readonly environments = computed(() => environmentRows(readValue(this.matrix())));
  protected readonly records = computed<readonly RunDeployRecord[]>(() => (readValue(this.recordPage())?.items ?? []).slice()
    .sort((a, b) => Date.parse(b.startedAtUtc) - Date.parse(a.startedAtUtc)));
  protected readonly recordTotal = computed(() => readValue(this.recordPage())?.total ?? 0);
  protected readonly outages = computed(() => this.records().filter(record => typeof record.outageSeconds === 'number'));
  protected readonly medianOutage = computed(() => median(this.outages().map(record => record.outageSeconds)));
  protected readonly durations = computed(() => this.records().map(recordSeconds).filter((value): value is number => value !== null));
  protected readonly medianDuration = computed(() => median(this.durations()));

  protected readonly missing = MISSING;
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

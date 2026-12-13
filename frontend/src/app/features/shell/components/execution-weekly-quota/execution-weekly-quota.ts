import { DatePipe, DecimalPipe, DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, inject, signal } from '@angular/core';
import { forkJoin, map } from 'rxjs';
import { CLI_TYPES } from '../../../../models/task.model';
import { cliTypeLabel } from '../../../../services/format.util';
import { NowTickService } from '../../../../services/now-tick.service';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { QuotaApiService, type QuotaForecast, type QuotaHistoryResponse } from '../../../quota';
import { pollExecutionEvidence, readExecutionEvidence } from '../../services/execution-evidence-poll';

const QUOTA_REFRESH_MS = 300_000;
const QUOTA_FRESHNESS_MS = 600_000;

const FORECAST_STATUS: Readonly<Record<QuotaForecast['status'], string>> = {
  'no-data': 'No samples',
  'insufficient-data': 'Insufficient samples',
  idle: 'No exhaustion time projected',
  reached: '100% observed',
  'full-before-reset': 'Full before reset',
  'resets-first': 'Resets before exhaustion',
  'unknown-reset': 'Reset unknown',
};

@Component({
  selector: 'app-execution-weekly-quota',
  standalone: true,
  imports: [DatePipe, DecimalPipe],
  templateUrl: './execution-weekly-quota.html',
  styleUrl: './execution-weekly-quota.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ExecutionWeeklyQuotaComponent {
  private readonly quotaApi = inject(QuotaApiService);
  private readonly document = inject(DOCUMENT);
  private readonly destroy = inject(DestroyRef);
  private readonly now = inject(NowTickService).now;
  readonly cliLabel = cliTypeLabel;
  readonly histories = signal<{ cli: typeof CLI_TYPES[number]; history: QuotaHistoryResponse | null; failed: boolean }[]>([]);

  constructor() {
    pollExecutionEvidence(this.document, this.destroy, QUOTA_REFRESH_MS, () => forkJoin(CLI_TYPES.map(cli =>
      readExecutionEvidence(this.quotaApi.getQuotaHistory(cli, 3)).pipe(map(result => ({ cli, ...result }))),
    ))).subscribe(results => {
      const previous = this.histories();
      this.histories.set(results.map(({ cli, value, failed }) => ({
        cli, history: value ?? previous.find(row => row.cli === cli)?.history ?? null, failed,
      })));
    });
  }

  href(route: string): string {
    return withRouteSegment(this.document.location.hash, route);
  }

  weekly(history: QuotaHistoryResponse | null) {
    return history?.windows.filter(row => row.kind === 'weekly') ?? [];
  }

  forecastState(forecast: QuotaForecast, failed: boolean): string {
    if (!forecast.currentAt) return 'No samples';
    if (failed || this.now() - Date.parse(forecast.currentAt) > QUOTA_FRESHNESS_MS
      || (forecast.resetAt && Date.parse(forecast.resetAt) <= this.now())) return 'Stale';
    if (forecast.status === 'idle' && forecast.ratePctPerHour === 0) return 'Flat series';
    return FORECAST_STATUS[forecast.status];
  }
}

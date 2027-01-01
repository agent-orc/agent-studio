import { DailyUseComponent } from '../daily-use/daily-use.component';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import type { HttpErrorResponse } from '@angular/common/http';
import { ProjectCycleTimeService } from '../../services/project-cycle-time.service';
import type { CycleTimeWindow } from '../../models/project-cycle-time.model';
import type {
  ProjectRunTimeCardsResponse,
  ProjectRunTimeDocsOnlyResponse,
  ProjectRunTimeResponse,
  RunTimeComposition,
  RunTimeGroupRow,
} from '../../models/project-run-time.model';
import { RunTimeResourcesComponent } from '../run-time-resources/run-time-resources.component';
import { RunTimeSharesComponent } from '../run-time-shares/run-time-shares.component';
import { RunTimeDaysComponent } from '../run-time-days/run-time-days.component';
import { RunTimeChecksComponent } from '../run-time-checks/run-time-checks.component';
import { RunTimeCardsComponent } from '../run-time-cards/run-time-cards.component';
import { RunTimeDocsOnlyComponent } from '../run-time-docs-only/run-time-docs-only.component';
import { formatCpuTime, formatHours, formatMinutes, formatShare } from './run-time-format';

interface Metric {
  key: string;
  label: string;
  value: string;
  detail: string;
}

/**
 * "Run time" section of the cycle-time page (AGT-4740): where the time inside
 * coding runs, reviews and the integration check goes, from breakdowns the
 * backend computed once per attempt. Read-only; the backend owns every number.
 */
@Component({
  selector: 'app-cycle-time-run-time',
  standalone: true,
  imports: [DailyUseComponent, RunTimeResourcesComponent, RunTimeSharesComponent, RunTimeDaysComponent, RunTimeChecksComponent, RunTimeCardsComponent, RunTimeDocsOnlyComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './cycle-time-run-time.component.html',
  styleUrl: './cycle-time-run-time.component.scss',
})
export class CycleTimeRunTimeComponent {
  private readonly api = inject(ProjectCycleTimeService);

  readonly projectName = input.required<string>();
  readonly window = input.required<CycleTimeWindow>();
  readonly openTask = output<{ jobId: string; watchPath: string }>();

  readonly data = signal<ProjectRunTimeResponse | null>(null);
  readonly error = signal<string | null>(null);
  readonly loading = signal(false);
  readonly cards = signal<ProjectRunTimeCardsResponse | null>(null);
  readonly cardsError = signal<string | null>(null);
  readonly docsOnly = signal<ProjectRunTimeDocsOnlyResponse | null>(null);
  readonly docsOnlyError = signal<string | null>(null);

  readonly hasData = computed(() => {
    const coverage = this.data()?.coverage;
    return !!coverage && coverage.codingAttempts + coverage.reviews + coverage.integrationChecks > 0;
  });

  readonly metrics = computed<Metric[]>(() => {
    const d = this.data();
    if (!d) return [];
    const coding = d.composition.find(c => c.kind === 'coding');
    const highLoad = d.loadPressure.find(p => p.source === 'coding' && p.category === 'all');
    const share = (c: RunTimeComposition | undefined, category: string) =>
      c?.categories.find(s => s.category === category)?.share ?? null;
    return [
      { key: 'coding-model', label: 'Coding: model share', value: formatShare(share(coding, 'model')),
        detail: `commands ${formatShare(coding ? 1 - (share(coding, 'model') ?? 0) : null)} of ${formatHours(coding?.wallSeconds)}` },
      { key: 'coding-build', label: 'Coding: build share', value: formatShare(share(coding, 'build')),
        detail: `tests ${formatShare(share(coding, 'tests'))}, lint and guards ${formatShare(share(coding, 'lintGuards'))}` },
      { key: 'review-median', label: 'Review median', value: formatMinutes(d.review.p50WallSeconds),
        detail: `aspects ${formatMinutes(d.review.meanAspectUnionSeconds)} of wall time on average` },
      { key: 'integration-median', label: 'Integration check median', value: formatMinutes(d.integration.p50Seconds),
        detail: `${d.integration.count} checks, ${d.integration.failed} failed` },
      { key: 'high-load', label: 'Checks at high load', value: formatShare(highLoad?.highLoadShare ?? null),
        detail: highLoad?.measuredHours
          ? `${formatHours(highLoad.highLoadHours * 3600)} of ${formatHours(highLoad.measuredHours * 3600)} coding check time at load of 2 per thread or more`
          : 'host load not recorded' },
      { key: 'cpu', label: 'CPU per coding run', value: formatCpuTime(d.cpu.p50Seconds),
        detail: d.cpu.runs ? `median of ${d.cpu.runs} runs${d.cpu.p50QuotaPercent ? `, quota ${d.cpu.p50QuotaPercent} %` : ''}` : 'not recorded' },
    ];
  });

  readonly groups = computed<RunTimeGroupRow[]>(() => this.data()?.groups ?? []);
  readonly outcomes = computed(() => (this.data()?.review.outcomes ?? []).map(o => `${o.outcome} ${o.count}`).join(' · '));
  readonly reviewSums = computed(() => (this.data()?.review.meanCategorySums ?? [])
    .map(s => `${s.label} ${formatMinutes(s.seconds)}`).join(' · '));

  readonly hours = formatHours;

  constructor() {
    effect(() => {
      const name = this.projectName();
      const window = this.window();
      if (name) this.refresh(name, window);
    });
  }

  groupShare(row: RunTimeGroupRow, category: string): string {
    return formatShare(row.categories.find(c => c.category === category)?.share ?? 0);
  }

  groupKey(row: RunTimeGroupRow): string {
    return `${row.kind}|${row.dimension}|${row.value}`;
  }

  private requestSeq = 0;
  private cardsSeq = 0;
  private docsOnlySeq = 0;

  private refresh(name: string, window: CycleTimeWindow): void {
    this.refreshCards(name, window);
    this.refreshDocsOnly(name, window);
    const seq = ++this.requestSeq;
    this.loading.set(true);
    this.error.set(null);
    this.api.loadRunTime(name, window).subscribe({
      next: response => {
        if (seq !== this.requestSeq) return;
        // An older backend without the route answers through a catch-all; show nothing rather than break.
        this.data.set(response?.coverage ? response : null);
        this.loading.set(false);
      },
      error: (err: HttpErrorResponse) => {
        if (seq !== this.requestSeq) return;
        this.data.set(null);
        this.error.set(err?.error?.error ?? err?.message ?? 'Could not load the run-time report.');
        this.loading.set(false);
      },
    });
  }

  /** The cards view joins the cycle-time read model; it loads on its own so a slow join never hides the run-time numbers. */
  private refreshCards(name: string, window: CycleTimeWindow): void {
    const seq = ++this.cardsSeq;
    this.cardsError.set(null);
    this.api.loadRunTimeCards(name, window).subscribe({
      next: response => {
        if (seq !== this.cardsSeq) return;
        this.cards.set(response?.builds ? response : null);
      },
      error: (err: HttpErrorResponse) => {
        if (seq !== this.cardsSeq) return;
        this.cards.set(null);
        this.cardsError.set(err?.error?.error ?? err?.message ?? 'Could not load builds and waits per card.');
      },
    });
  }

  /** The docs-only view (AGT-4771) joins the same read model; it loads on its own like the cards view. */
  private refreshDocsOnly(name: string, window: CycleTimeWindow): void {
    const seq = ++this.docsOnlySeq;
    this.docsOnlyError.set(null);
    this.api.loadRunTimeDocsOnly(name, window).subscribe({
      next: response => {
        if (seq !== this.docsOnlySeq) return;
        this.docsOnly.set(response?.stages ? response : null);
      },
      error: (err: HttpErrorResponse) => {
        if (seq !== this.docsOnlySeq) return;
        this.docsOnly.set(null);
        this.docsOnlyError.set(err?.error?.error ?? err?.message ?? 'Could not load the documentation-only cards.');
      },
    });
  }
}

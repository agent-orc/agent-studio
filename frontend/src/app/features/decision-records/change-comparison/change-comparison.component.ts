import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { CurrencyPipe, DatePipe, PercentPipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  decisionRecordUrl,
  type ChangeComparison, type ChangeComparisonView, type ComparisonCandidate, type ComparisonPlan, type ComparisonSide,
} from '../decision-record';

type Tone = 'success' | 'danger' | 'neutral' | 'warning' | 'info';

const summaryLabels: Record<NonNullable<ChangeComparison['summary']>, string> = {
  'new-better': 'New version better', 'new-worse': 'New version worse', 'same': 'No difference',
};
const stateLabels: Record<ChangeComparison['state'], string> = {
  running: 'Running', completed: 'Completed', failed: 'Failed', interrupted: 'Interrupted',
};
const verdictLabels: Record<NonNullable<ComparisonSide['verdict']>, string> = { better: 'Better', worse: 'Worse', same: 'Same' };
const kindLabels: Record<ComparisonCandidate['kind'], string> = { 'team-member': 'Team member run', engine: 'Engine decision call', coding: 'Coding run' };

/** While a comparison runs, the page reads its progress this often. */
const pollMs = 5_000;

/**
 * AGT-4979: the optional comparison run of a prompt or skill change (owner decision E57). It shows the
 * sampled cases, model, level and cost estimate first; only the Owner starts it. The kept result lists
 * the blind judge's verdict on the old and the new version per case, a summary and the actual cost.
 */
@Component({
  selector: 'app-change-comparison',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, CurrencyPipe, DatePipe, PercentPipe, LoadingSurfaceComponent, PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './change-comparison.component.html',
  styleUrl: './change-comparison.component.scss',
})
export class ChangeComparisonComponent {
  private readonly http = inject(HttpClient);
  readonly recordId = input.required<string>();
  /** The Owner may start a run; everyone who reads the record sees the estimate and the result. */
  readonly canStart = input(false);

  protected readonly view = signal<ChangeComparisonView | null>(null);
  protected readonly error = signal<'missing' | 'failed' | null>(null);
  protected readonly cases = signal<number | null>(null);
  protected readonly starting = signal(false);
  protected readonly startError = signal('');
  protected readonly plan = computed(() => this.view()?.plan ?? null);
  protected readonly result = computed(() => this.view()?.result ?? null);
  protected readonly replayable = computed(() => this.plan()?.cases.filter(item => item.replayable !== false).length ?? 0);
  protected readonly blockedBy = computed(() => {
    const run = this.result();
    const report = run?.report;
    if (run?.state !== 'completed' || !report || report.insufficient || report.passes) return '';
    return report.criteria
      .filter(row => (row.criterion === 'correctness' || row.criterion === 'completeness') && row.losses > row.wins)
      .map(row => this.criteria[row.criterion]).join(' and ');
  });
  protected readonly versions = [
    { key: 'old', label: 'Old version' }, { key: 'new', label: 'New version' },
  ] as const;
  protected readonly scored = computed(() => this.result()?.cases.filter(item => !item.error).length ?? 0);

  /** Bumped to read the comparison again while it runs. */
  private readonly refresh = signal(0);

  constructor() {
    effect(onCleanup => {
      const url = decisionRecordUrl(this.recordId()) + '/comparison';
      const cases = this.cases();
      this.refresh();
      // GET never calls a model: it samples the cases, prices them and returns the kept result.
      const request = this.http.get<ChangeComparisonView>(url + (cases === null ? '' : '?cases=' + cases)).subscribe({
        next: value => {
          this.error.set(null);
          this.view.set({ plan: { ...value.plan, cases: value.plan?.cases ?? [] }, result: value.result ?? null });
        },
        error: (error: HttpErrorResponse) => this.error.set(error.status === 404 ? 'missing' : 'failed'),
      });
      onCleanup(() => request.unsubscribe());
    });
    effect(onCleanup => {
      if (this.result()?.state !== 'running') return;
      const timer = setTimeout(() => this.refresh.update(count => count + 1), pollMs);
      onCleanup(() => clearTimeout(timer));
    });
  }

  protected setCases(value: string): void {
    const count = Math.round(Number(value));
    const max = this.plan()?.maxLimit ?? 20;
    if (Number.isFinite(count) && count >= 1 && count <= max) this.cases.set(count);
  }

  protected start(plan: ComparisonPlan): void {
    this.starting.set(true);
    this.startError.set('');
    this.http.post<ChangeComparison>(decisionRecordUrl(this.recordId()) + '/comparison',
      { cases: plan.limit, estimatedUsd: plan.estimatedUsd }).subscribe({
      next: started => {
        this.starting.set(false);
        this.view.set({ plan, result: { ...started, cases: started.cases ?? [] } });
      },
      error: (error: HttpErrorResponse) => {
        this.starting.set(false);
        const body = error.error as { message?: string; plan?: ComparisonPlan } | null;
        if (body?.plan) this.view.update(view => view && { ...view, plan: { ...body.plan!, cases: body.plan!.cases ?? [] } });
        this.startError.set(body?.message ?? 'The comparison could not be started.');
      },
    });
  }

  protected models(plan: ComparisonPlan): string {
    return [...new Set(plan.cases.map(item => item.model + (item.thinkingLevel ? ' · ' + item.thinkingLevel : '')))].join(', ');
  }

  protected readonly criteria = {
    correctness: 'Correctness and tests', permissionSafety: 'Permission safety',
    completeness: 'Content completeness', style: 'Style',
  };

  protected kind(value: ComparisonCandidate['kind']): string { return kindLabels[value]; }
  protected stateLabel(value: ChangeComparison): string {
    if (value.report && value.state === 'completed') {
      if (value.report.insufficient) return 'Insufficient evidence';
      return value.report.passes ? 'Release criteria met' : 'Release blocked';
    }
    return value.state === 'completed' && value.summary ? summaryLabels[value.summary] : stateLabels[value.state];
  }

  protected stateTone(value: ChangeComparison): Tone {
    if (value.state === 'running') return 'info';
    if (value.state !== 'completed') return 'warning';
    if (value.report?.insufficient) return 'warning';
    if (value.report) return value.report.passes ? 'success' : 'danger';
    return value.summary === 'new-better' ? 'success' : value.summary === 'new-worse' ? 'danger' : 'neutral';
  }

  protected verdict(side: ComparisonSide): string { return side.verdict ? verdictLabels[side.verdict] : 'None'; }
  protected verdictTone(side: ComparisonSide): Tone {
    return side.verdict === 'better' ? 'success' : side.verdict === 'worse' ? 'danger' : 'neutral';
  }
}

import { DatePipe, DecimalPipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { modelCallScopeHash } from '../../../model-call-navigation';
import { callLabel } from '../model-call-explorer.models';
import { StandingEvidence, StandingExample, StandingRow, StandingScope, StandingView } from '../model-call-standing.models';

@Component({
  selector: 'app-model-call-standing',
  imports: [DatePipe, DecimalPipe, NgTemplateOutlet],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './model-call-standing.component.html',
  styleUrl: './model-call-standing.component.scss',
})
export class ModelCallStandingComponent {
  private readonly http = inject(HttpClient);
  readonly mode = input.required<Exclude<StandingView, 'explorer'>>();
  readonly scope = input.required<StandingScope>();
  readonly evidence = signal<StandingEvidence | null>(null);
  readonly pin = output<string>();
  readonly error = signal('');
  readonly pending = signal(false);
  readonly label = callLabel;
  readonly hostLabel = (host: string): string => host === 'unknown' ? 'Unknown host' : host;
  readonly hasMeasure = (value: number | null | undefined): value is number => value != null;
  readonly hosts = computed(() => {
    const groups = groupBy(this.evidence()?.rows ?? [], row => row.host);
    return [...groups].sort(([a], [b]) => Number(a === 'unknown') - Number(b === 'unknown') || a.localeCompare(b))
      .map(([host, rows]) => ({ host, steps: [...groupBy(rows, row => row.step)]
        .sort(([a], [b]) => a.localeCompare(b)).map(([step, items]) => ({ step, items })) }));
  });
  readonly steps = computed(() => [...new Set(this.hosts().flatMap(host => host.steps.map(group => group.step)))].sort());
  readonly timeline = computed(() => {
    const rows = [...(this.evidence()?.rows ?? [])].sort((a, b) => a.lastMs - b.lastMs);
    let cumulative: number | null = null;
    return rows.map(row => {
      if (row.totals?.listUsd != null) cumulative = (cumulative ?? 0) + row.totals.listUsd;
      return { row, cumulative };
    });
  });
  readonly hotspot = computed(() => {
    const rows = this.evidence()?.rows ?? [];
    const candidates = rows.flatMap(row => (row.waiting ?? [])
      .filter(wait => wait.classifier !== 'unverified wait label' && wait.responses >= 10)
      .map(wait => ({ row, wait })));
    return candidates.sort((a, b) => b.wait.knownTokens - a.wait.knownTokens)[0];
  });

  constructor() {
    effect(onCleanup => {
      const mode = this.mode();
      const scope = this.scope();
      this.evidence.set(null);
      this.error.set('');
      if (mode === 'lifecycle' && !scope.card) {
        this.pending.set(false);
        return;
      }
      this.pending.set(true);
      const params = {
        fromMs: scope.fromMs, untilMs: scope.untilMs, ...scope.filters,
        ...(scope.card ? { card: scope.card } : {}), ...(scope.snapshot ? { snapshot: scope.snapshot } : {}),
      };
      const request = this.http.get<StandingEvidence>(
        `/api/v1/projects/${encodeURIComponent(scope.project)}/model-calls/${mode}`, { params }).subscribe({
        next: result => { this.evidence.set(result); this.pending.set(false); this.pin.emit(result.snapshot); },
        error: (error: HttpErrorResponse) => {
          this.pending.set(false);
          this.error.set(error.status === 409 ? 'Ledger data changed. Apply filters to refresh this window.'
            : error.status === 404 ? 'This card or ledger view is unavailable in the selected project.'
              : 'Model call evidence could not be loaded.');
        },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  cell(host: { steps: { step: string; items: StandingRow[] }[] }, step: string): StandingRow[] {
    return host.steps.find(group => group.step === step)?.items ?? [];
  }

  title(row: StandingRow): string {
    if (row.step === 'card-created') return 'Card created';
    if (row.step === 'auto-tag') return 'Card creation · Auto-tag';
    if (row.discoveries?.length) return 'Finding discovery';
    if (row.provenance?.verificationFindingIds?.length) return 'Finding verification';
    const cause = row.provenance?.trigger.cause;
    if (cause === 'BlockingFinding' || cause === 'Concern') return `Remediation · ${callLabel(cause)}`;
    return this.label(row.step);
  }

  discoveryResponse(row: StandingRow): StandingRow | undefined {
    return this.evidence()?.rows.find(candidate =>
      candidate.attempt === row.attempt && candidate.provenance?.aspect === row.step && candidate.example);
  }

  link(row?: StandingRow, example?: StandingExample, lifecycle = false, card?: string): string {
    const scope = this.scope();
    const params = new URLSearchParams({
      project: scope.project, from: new Date(scope.fromMs).toISOString().slice(0, 23),
      until: new Date(scope.untilMs).toISOString().slice(0, 23), ...scope.filters,
    });
    const selectedCard = card ?? scope.card;
    if (selectedCard) params.set('card', selectedCard);
    if (this.evidence()?.snapshot) params.set('snapshot', this.evidence()!.snapshot);
    if (lifecycle) params.set('view', 'lifecycle');
    if (row) {
      params.set('host', row.host);
      params.set('step', row.step);
    }
    if (example) {
      params.set('selectedCard', example.card);
      params.set('run', String(example.run));
      params.set('response', example.response);
    }
    return modelCallScopeHash(window.location.hash, params);
  }
}


function groupBy<T>(items: readonly T[], keyOf: (item: T) => string): Map<string, T[]> {
  const groups = new Map<string, T[]>();
  for (const item of items) {
    const key = keyOf(item);
    const group = groups.get(key);
    if (group) group.push(item);
    else groups.set(key, [item]);
  }
  return groups;
}

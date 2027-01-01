import { DatePipe, DecimalPipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { firstValueFrom, fromEvent } from 'rxjs';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { routeSegmentOf } from '../../../../core/navigation/url-hash.util';
import { ModelCallSavedScopes } from './model-call-saved-scopes';
import { modelCallScopeFromHash, modelCallScopeHash } from '../../model-call-navigation';
import { ModelCallOverviewComponent } from './model-call-overview/model-call-overview.component';
import { ModelCallReceiptComponent } from './model-call-receipt/model-call-receipt.component';
import { ModelCallStandingComponent } from './model-call-standing/model-call-standing.component';
import { StandingView } from './model-call-standing.models';
import { ModelCallScenarioComponent } from './model-call-scenario/model-call-scenario.component';
import { CallDetail, CallRow, CallWindow, CompareMode, Dimension, LedgerProject, ScopeFilters, callLabel, dimensions } from './model-call-explorer.models';

type Side = 'A' | 'B';
interface Scope {
  project: string;
  fromMs: number;
  untilMs: number;
  card?: string;
  filters: ScopeFilters;
  group: string;
  rank: string;
  compare: CompareMode;
  compareFromMs?: number;
  compareModel?: string;
}
const dayMs = 86_400_000;

@Component({
  selector: 'app-model-call-explorer',
  providers: [ModelCallSavedScopes],
  imports: [DatePipe, DecimalPipe, NgTemplateOutlet, DisclosureMarkerComponent, ModelCallOverviewComponent,
    ModelCallReceiptComponent, ModelCallScenarioComponent, ModelCallStandingComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './model-call-explorer.component.html',
  styleUrl: './model-call-explorer.component.scss',
})
export class ModelCallExplorerComponent {
  private readonly http = inject(HttpClient);
  private generation = 0;
  readonly scope = signal<Scope | null>(null);
  readonly view = signal<StandingView>('explorer');
  private readonly requestedSnapshot = signal<string | undefined>(undefined);
  private standingSnapshot?: string;
  readonly standingScope = computed(() => {
    const scope = this.scope();
    return scope ? { ...scope, snapshot: this.requestedSnapshot() } : null;
  });
  readonly projects = signal<LedgerProject[]>([]);
  readonly project = signal('');
  readonly from = signal(this.utcInput(Date.now() - dayMs));
  readonly until = signal(this.utcInput(Date.now() + 1000));
  readonly cardFilter = signal('');
  readonly filters = signal<ScopeFilters>({});
  readonly group = signal('card');
  readonly rank = signal('tokens');
  readonly compare = signal<CompareMode>('');
  readonly compareFrom = signal(this.utcInput(Date.now() - 2 * dayMs));
  readonly compareModel = signal('');
  readonly filtersOpen = signal(true);
  readonly dimensions = dimensions;
  readonly savedScopes = inject(ModelCallSavedScopes);
  readonly result = signal<CallWindow | null>(null);
  readonly comparison = signal<CallWindow | null>(null);
  readonly side = signal<Side>('A');
  readonly groupKey = signal<string | null>(null);
  readonly bucket = signal<number | null>(null);
  readonly card = signal<string | null>(null);
  readonly cards = signal<CallWindow | null>(null);
  readonly runs = signal<CallWindow | null>(null);
  readonly run = signal<string | null>(null);
  readonly responses = signal<CallWindow | null>(null);
  readonly detail = signal<CallDetail | null>(null);
  readonly responseId = signal<string | null>(null);
  readonly linkedResponse = signal<string | null>(null);
  readonly error = signal('');
  readonly loading = signal(false);
  readonly label = callLabel;
  readonly activeWindow = computed(() => this.side() === 'B' ? this.comparison() : this.result());
  readonly groupLabel = computed(() => dimensions.find(item => item.key === this.scope()?.group)?.label ?? 'Card');
  readonly activeFilters = computed(() => {
    const scope = this.scope();
    if (!scope) return {};
    return {
      ...scope.filters,
      ...(this.side() === 'B' && scope.compare === 'model' ? { model: scope.compareModel! } : {}),
      ...(this.groupKey() !== null ? { [scope.group]: this.groupKey()! } : {}),
    };
  });
  readonly scenarioScope = computed(() => {
    const scope = this.scope();
    if (!scope || !this.result()) return null;
    return {
      ...this.windowParams(),
      ...(this.card() ? { card: this.card()! } : {}),
      ...(this.run() ? { run: Number(this.run()) } : {}),
    };
  });
  readonly remainingResponses = computed(() => {
    const window = this.responses();
    return window ? window.totals.calls - window.responses.length : 0;
  });
  readonly runLabel = computed(() => this.runs()?.groups.find(group => group.key === this.run())?.label ?? `Run ${this.run()}`);

  constructor() {
    inject(DestroyRef).onDestroy(() => this.generation++);
    fromEvent(window, 'hashchange').pipe(takeUntilDestroyed()).subscribe(() => {
      if (routeSegmentOf(window.location.hash) !== '/workspace/settings/tokens/model-calls') return;
      const params = modelCallScopeFromHash(window.location.hash);
      if (params.has('project')) void this.restore(params);
      else this.view.set(this.readView(params));
    });
    this.http.get<{ projectId?: string; name?: string; id?: string; displayName?: string }[]>('/api/v1/projects')
      .pipe(takeUntilDestroyed())
      .subscribe({
        next: projects => {
          const available = projects.flatMap(item => {
            const id = item.projectId ?? item.id;
            const label = item.name ?? item.displayName;
            return id && label ? [{ id, label }] : [];
          });
          this.projects.set(available);
          const initial = modelCallScopeFromHash(window.location.hash);
          if (initial.has('project')) void this.restore(initial);
          else {
            this.view.set(this.readView(initial));
            if (available.length === 1) this.project.set(available[0].id);
          }
        },
        error: () => this.error.set('Projects could not be loaded.'),
      });
  }

  updateFilter(key: Dimension, value: string): void {
    this.filters.update(filters => ({ ...filters, [key]: value }));
  }

  async apply(restore?: URLSearchParams): Promise<void> {
    const fromMs = Date.parse(this.from() + 'Z');
    const untilMs = Date.parse(this.until() + 'Z');
    const compareFromMs = Date.parse(this.compareFrom() + 'Z');
    const compare = this.view() === 'explorer' ? this.compare() : '';
    const compareModel = this.compareModel().trim();
    const filters: ScopeFilters = Object.fromEntries(dimensions.flatMap(({ key }) => {
      const value = this.filters()[key]?.trim();
      return value ? [[key, value]] : [];
    }));
    this.invalidate();
    this.clearBranch();
    this.side.set('A');
    this.result.set(null);
    this.comparison.set(null);
    this.scope.set(null);
    if (!this.project() || !Number.isFinite(fromMs) || !Number.isFinite(untilMs) || fromMs >= untilMs ||
        untilMs - fromMs > 31 * dayMs) {
      this.error.set('Choose a project and a UTC window of up to 31 days.');
      return;
    }
    if ((compare === 'period' && !Number.isFinite(compareFromMs)) ||
        (compare === 'model' && (!filters.model || !compareModel || filters.model === compareModel))) {
      this.error.set('Enter a comparison start or two distinct model IDs.');
      return;
    }
    const card = this.cardFilter().trim().replace(/^[a-z][a-z0-9]{0,11}-[0-9]+$/i, key => key.toUpperCase());
    const scope: Scope = {
      project: this.project(), fromMs, untilMs, card: card || undefined,
      filters, group: this.group(), rank: this.rank(), compare,
      compareFromMs: compare === 'period' ? compareFromMs : undefined,
      compareModel: compare === 'model' ? compareModel : undefined,
    };
    this.requestedSnapshot.set(restore?.get('snapshot') ?? undefined);
    this.standingSnapshot = undefined;
    this.scope.set(scope);
    if (this.view() !== 'explorer') {
      this.filtersOpen.set(!scope.card && this.view() === 'lifecycle');
      this.writeLink();
      return;
    }
    const root = { group: scope.group, rank: scope.rank, series: true };
    const accepted = await this.load(async () => {
      const first = await this.window({ ...root, snapshot: restore?.get('snapshot') ?? '' });
      const second = compare ? await this.window({ ...root, snapshot: first.explorer?.snapshot ?? '' }, 'B') : null;
      return { first, second };
    }, ({ first, second }) => {
      this.result.set(first);
      this.comparison.set(second);
      this.filtersOpen.set(false);
    });
    if (!accepted) return;
    if (restore?.get('side') === 'B' && this.comparison()) this.side.set('B');
    const group = restore?.get('row') ?? null;
    const bucket = restore?.get('bucket');
    if (group !== null || bucket != null) {
      if (!await this.openBranch(group, bucket != null ? Number(bucket) : null)) return;
    }
    const selectedCard = restore?.get('selectedCard');
    const run = restore?.get('run');
    if (selectedCard && !await this.openCard(selectedCard)) return;
    if (selectedCard && run && !await this.openRun(run)) return;
    const selectedResponse = restore?.get('response');
    if (selectedResponse && run && selectedCard) {
      const row = this.responses()?.responses.find(item => item.id === selectedResponse);
      if (row) await this.openResponse(row);
      else {
        let selected: CallRow | undefined;
        if (!await this.load(() => this.window({ selectedResponse }), value => selected = value.responses[0])) return;
        if (selected) await this.openResponse(selected);
      }
    }
    this.writeLink();
  }

  async openBranch(group: string | null, bucket: number | null): Promise<boolean> {
    this.invalidate();
    this.clearBranch();
    this.groupKey.set(group);
    this.bucket.set(bucket);
    const loaded = await this.load(() => this.window({ group: 'card', rank: this.scope()!.rank }),
      value => this.cards.set(value));
    if (loaded) this.writeLink();
    return loaded;
  }

  changeSide(side: Side): void {
    this.invalidate();
    this.side.set(side);
    this.clearBranch();
    this.writeLink();
  }

  backToRankings(): void {
    this.invalidate();
    this.clearBranch();
    this.writeLink();
  }

  async openCard(card: string): Promise<boolean> {
    this.clearCard();
    this.card.set(card);
    const loaded = await this.load(() => this.window({ card }), value => this.runs.set(value));
    if (loaded) this.writeLink();
    return loaded;
  }

  closeCard(): void {
    this.invalidate();
    this.clearCard();
    this.writeLink();
  }

  async openRun(run: string): Promise<boolean> {
    this.run.set(run);
    this.responses.set(null);
    this.clearResponse();
    const loaded = await this.load(() => this.window({}), value => this.responses.set(value));
    if (loaded) this.writeLink();
    return loaded;
  }

  async more(): Promise<void> {
    const previous = this.responses();
    if (!previous?.nextCursor) return;
    await this.load(() => this.window({ cursor: previous.nextCursor! }), value => this.responses.set({
      ...value,
      responses: [...previous.responses, ...value.responses],
    }));
  }

  async openResponse(row: CallRow): Promise<void> {
    this.detail.set(null);
    this.responseId.set(row.id);
    const snapshot = this.result()?.explorer?.snapshot;
    const params: Record<string, string | number> = {
      ...(row.usageRevision && row.priceRevision ? { usageRevision: row.usageRevision, priceRevision: row.priceRevision } : {}),
      ...(snapshot ? { snapshot } : {}),
    };
    const loaded = await this.load(() => firstValueFrom(this.http.get<CallDetail>(this.url(row.id), { params })),
      detail => this.detail.set(detail));
    if (loaded) {
      this.writeLink();
      requestAnimationFrame(() => {
        if (this.responseId() === row.id) document.getElementById('model-call-receipt')?.focus();
      });
    }
  }

  useRound(id: string): void {
    this.linkedResponse.set(id);
    document.getElementById('model-call-scenarios')?.focus();
  }

  restoreSaved(scope: string): void {
    void this.restore(new URLSearchParams(scope));
  }

  async restore(params: URLSearchParams): Promise<void> {
    const project = params.get('project') ?? '';
    this.project.set(this.projects().find(item => item.id === project || item.label === project)?.id ?? project);
    this.from.set(params.get('from') ?? this.utcInput(Date.now() -
      (params.get('view') === 'lifecycle' && params.has('card') ? 30 : 1) * dayMs));
    this.until.set(params.get('until') ?? this.utcInput(Date.now() + 1000));
    this.view.set(this.readView(params));
    this.cardFilter.set(params.get('card') ?? '');
    this.filters.set(Object.fromEntries(dimensions.map(({ key }) => [key, params.get(key) ?? ''])));
    const group = params.get('group');
    this.group.set(dimensions.some(dim => dim.key === group) ? group! : 'card');
    this.rank.set(params.get('rank') === 'usd' ? 'usd' : 'tokens');
    const compare = params.get('compare');
    this.compare.set(compare === 'period' || compare === 'model' ? compare : '');
    this.compareFrom.set(params.get('compareFrom') ?? this.utcInput(Date.now() - 2 * dayMs));
    this.compareModel.set(params.get('compareModel') ?? '');
    await this.apply(params);
  }

  private readView(params: URLSearchParams): StandingView {
    const view = params.get('view');
    return view === 'pipeline' || view === 'lifecycle' ? view : 'explorer';
  }

  viewLink(view: StandingView, card?: string): string {
    const params = this.scope() ? this.linkParams(true) : modelCallScopeFromHash(window.location.hash);
    if (view === 'explorer') params.delete('view');
    else params.set('view', view);
    if (card) {
      params.set('card', card);
      const { fromMs, untilMs } = this.windowParams();
      params.set('from', this.utcInput(Number(fromMs)));
      params.set('until', this.utcInput(Number(untilMs)));
      for (const [key, value] of Object.entries(this.activeFilters())) params.set(key, value);
    }
    if (this.view() !== view) {
      for (const key of ['side', 'row', 'bucket', 'selectedCard', 'run', 'response']) params.delete(key);
    }
    return modelCallScopeHash(window.location.hash, params);
  }

  pinStanding(snapshot: string): void {
    this.standingSnapshot = snapshot;
    this.writeLink();
  }

  private clearBranch(): void {
    this.groupKey.set(null);
    this.bucket.set(null);
    this.cards.set(null);
    this.clearCard();
  }

  private clearCard(): void {
    this.card.set(null);
    this.runs.set(null);
    this.run.set(null);
    this.responses.set(null);
    this.clearResponse();
  }

  private clearResponse(): void {
    this.detail.set(null);
    this.responseId.set(null);
    this.linkedResponse.set(null);
  }

  private invalidate(): void {
    this.generation++;
    this.loading.set(false);
    this.error.set('');
  }

  private windowParams(side = this.side()): Record<string, string | number> {
    const scope = this.scope()!;
    const fromMs = side === 'B' && scope.compare === 'period' ? scope.compareFromMs! : scope.fromMs;
    const snapshot = this.result()?.explorer?.snapshot;
    return {
      fromMs, untilMs: fromMs + scope.untilMs - scope.fromMs,
      ...this.activeFilters(),
      ...(side === 'B' && scope.compare === 'model' ? { model: scope.compareModel! } : {}),
      ...(scope.card ? { card: scope.card } : {}), ...(this.card() ? { card: this.card()! } : {}),
      ...(this.run() ? { run: this.run()! } : {}),
      ...(this.bucket() !== null ? { bucket: this.bucket()! } : {}),
      ...(snapshot ? { snapshot } : {}),
    };
  }

  private window(filters: Record<string, string | boolean>, side = this.side()): Promise<CallWindow> {
    const params = { ...this.windowParams(side), ...filters };
    if (params['snapshot'] === '') delete params['snapshot'];
    return firstValueFrom(this.http.get<CallWindow>(this.url('explore'), { params }));
  }

  private linkParams(selection: boolean): URLSearchParams {
    const scope = this.scope()!;
    const params = new URLSearchParams({
      project: scope.project, from: this.utcInput(scope.fromMs), until: this.utcInput(scope.untilMs),
      group: scope.group, rank: scope.rank, ...scope.filters,
    });
    if (scope.card) params.set('card', scope.card);
    if (this.view() !== 'explorer') params.set('view', this.view());
    if (scope.compare) params.set('compare', scope.compare);
    if (scope.compareFromMs !== undefined) params.set('compareFrom', this.utcInput(scope.compareFromMs));
    if (scope.compareModel) params.set('compareModel', scope.compareModel);
    if (!selection) return params;
    const values = {
      side: this.side(), row: this.groupKey(), bucket: this.bucket()?.toString(), selectedCard: this.card(),
      run: this.run(), response: this.responseId(), snapshot: this.result()?.explorer?.snapshot ?? this.standingSnapshot ?? this.requestedSnapshot(),
    };
    for (const [key, value] of Object.entries(values)) if (value != null) params.set(key, value);
    return params;
  }

  savedScope(): string { return this.linkParams(false).toString(); }

  private writeLink(): void {
    const hash = modelCallScopeHash(window.location.hash, this.linkParams(true));
    history.replaceState(history.state, '', hash);
  }

  private url(segment: string): string {
    return `/api/v1/projects/${encodeURIComponent(this.scope()!.project)}/model-calls/${encodeURIComponent(segment)}`;
  }

  private utcInput(ms: number): string {
    return new Date(ms).toISOString().slice(0, 23);
  }

  private async load<T>(request: () => Promise<T>, accept: (value: T) => void): Promise<boolean> {
    const generation = ++this.generation;
    this.loading.set(true);
    this.error.set('');
    try {
      const value = await request();
      if (generation !== this.generation) return false;
      accept(value);
      return true;
    } catch (error) {
      if (generation === this.generation) {
        const stale = error instanceof HttpErrorResponse && error.status === 409;
        this.error.set(stale ? 'Ledger data changed. Apply filters to refresh this scope.'
          : 'Model Calls could not load for this project and window.');
      }
      return false;
    } finally {
      if (generation === this.generation) this.loading.set(false);
    }
  }
}

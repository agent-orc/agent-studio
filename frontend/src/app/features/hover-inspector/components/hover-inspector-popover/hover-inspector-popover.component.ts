import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { map, of, startWith, switchMap, type Observable } from 'rxjs';
import { tokenAnalysisCardHash } from '../../../../core/navigation/token-analysis-link';
import { decisionCostView, decisionInspectorView, type DecisionCostView, type DecisionInspectorView } from '../../decision-breakdown.util';
import type { CardUsageTarget, HoverInspectorTarget, UsageBreakdown, UsageMedianDelta } from '../../hover-inspector.model';
import { HoverInspectorDataService } from '../../services/hover-inspector-data.service';
import { breakdownFromCardDetail, breakdownFromRun, breakdownFromSummary, medianDelta } from '../../usage-breakdown.util';
import { DecisionInspectorPanelComponent } from '../decision-inspector-panel/decision-inspector-panel.component';
import { UsageInspectorPanelComponent } from '../usage-inspector-panel/usage-inspector-panel.component';

type Loaded<T> = { state: 'loading' } | { state: 'empty'; message: string } | { state: 'ready'; value: T };

interface UsageContent {
  breakdown: UsageBreakdown;
  median: UsageMedianDelta | null;
  analysisHref: string | null;
}

interface DecisionContent {
  view: DecisionInspectorView;
  cost: DecisionCostView | null;
  costLoading: boolean;
}

/**
 * The hover inspector panel (AGT-5028). `HoverInspectorDirective` creates it
 * on open, portals it to the body overlay layer and positions it; this
 * component resolves its target through the page-cached data service.
 */
@Component({
  selector: 'app-hover-inspector-popover',
  standalone: true,
  imports: [UsageInspectorPanelComponent, DecisionInspectorPanelComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './hover-inspector-popover.component.html',
  styleUrl: './hover-inspector-popover.component.scss',
  host: {
    role: 'dialog',
    tabindex: '-1',
    'data-testid': 'hover-inspector',
    '[attr.data-inspector-kind]': 'target().kind',
    '[attr.aria-label]': 'ariaLabel()',
    '[attr.aria-busy]': "content().state === 'loading' ? 'true' : null",
  },
})
export class HoverInspectorPopoverComponent {
  readonly target = input.required<HoverInspectorTarget>();

  private readonly data = inject(HoverInspectorDataService);

  readonly ariaLabel = computed(() => {
    const target = this.target();
    switch (target.kind) {
      case 'card': return `Token and cost details of ${target.label}`;
      case 'run': return `Token and cost details of ${target.label}`;
      case 'decision': return `Decision ${target.id}`;
    }
  });

  readonly content = toSignal(
    toObservable(this.target).pipe(switchMap(target => this.load(target))),
    { initialValue: { state: 'loading' } as Loaded<UsageContent | DecisionContent> },
  );

  readonly usage = computed(() => {
    const value = this.content();
    return value.state === 'ready' && 'breakdown' in value.value ? value.value : null;
  });

  readonly decision = computed(() => {
    const value = this.content();
    return value.state === 'ready' && 'view' in value.value ? value.value : null;
  });

  private load(target: HoverInspectorTarget): Observable<Loaded<UsageContent | DecisionContent>> {
    switch (target.kind) {
      case 'card': return this.loadCard(target);
      case 'run': {
        const breakdown = breakdownFromRun(target.run, target.label, target.role);
        return of(breakdown
          ? { state: 'ready', value: { breakdown, median: null, analysisHref: null } }
          : { state: 'empty', message: 'This run recorded no token usage.' });
      }
      case 'decision': return this.loadDecision(target.id);
    }
  }

  /**
   * The card's own call rollup shows at once; the token analysis replaces it
   * when it answers, so a slow analysis never leaves the popover loading.
   */
  private loadCard(target: CardUsageTarget): Observable<Loaded<UsageContent>> {
    const title = `${target.label} · usage`;
    const analysisHref = tokenAnalysisCardHash('', target.project, target.jobId);
    const fallback: Loaded<UsageContent> = target.fallback
      ? { state: 'ready', value: { analysisHref, median: null, breakdown: breakdownFromSummary(target.fallback, title,
        { role: 'Recorded calls', durationMs: null, source: 'Recorded calls of the card' }) } }
      : { state: 'loading' };
    return this.data.cardDetail(target.project, target.jobId).pipe(
      switchMap((detail): Observable<Loaded<UsageContent>> => {
        if (!detail) {
          return of(fallback.state === 'ready' ? fallback : { state: 'empty', message: 'No token usage is recorded for this card.' });
        }
        const breakdown = {
          ...breakdownFromCardDetail(detail, title),
          modelMismatch: target.fallback?.hasModelMismatch === true,
        };
        return this.data.projectCards(target.project).pipe(
          map(cards => cards ? medianDelta(cards, {
            project: target.project,
            jobId: target.jobId,
            taskType: target.taskType,
            totalTokens: breakdown.totalTokens,
          }) : null),
          startWith(null),
          map((median): Loaded<UsageContent> => ({ state: 'ready', value: { breakdown, median, analysisHref } })),
        );
      }),
      startWith(fallback),
    );
  }

  private loadDecision(id: string): Observable<Loaded<DecisionContent>> {
    return this.data.decision(id).pipe(
      switchMap((record): Observable<Loaded<DecisionContent>> => {
        if (!record) return of({ state: 'empty', message: `Decision ${id} could not be loaded.` });
        const view = decisionInspectorView(record);
        return this.data.decisionCost(record.id).pipe(
          map(cost => ({ cost: cost ? decisionCostView(cost) : null, costLoading: false })),
          startWith({ cost: null, costLoading: true }),
          map((cost): Loaded<DecisionContent> => ({ state: 'ready', value: { view, ...cost } })),
        );
      }),
      startWith({ state: 'loading' } as Loaded<DecisionContent>),
    );
  }
}

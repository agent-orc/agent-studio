import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { catchError, defer, map, of, shareReplay, tap, type Observable } from 'rxjs';
import type {
  TokenAnalysisCard, TokenAnalysisCardDetail, TokenAnalysisResponse,
} from '../../../domain/tokens/token-analysis.model';
import { DecisionRecordsService } from '../../../services/decision-records.service';
import { MEDIAN_WINDOW_DAYS } from '../usage-breakdown.util';
import type { InspectedDecision, InspectedDecisionCost } from '../decision-breakdown.util';

/**
 * Reads the token analysis routes of AGT-3267 (the card drill-down and the
 * workspace analysis) and the decision record routes directly, so the shared
 * inspector does not depend on the token analysis feature.
 *
 * Loads hover inspector data on first open and keeps it for the page
 * (AGT-5028). Each request is shared while in flight; a failed request is
 * dropped from the cache so the next open asks again.
 */
@Injectable({ providedIn: 'root' })
export class HoverInspectorDataService {
  private readonly http = inject(HttpClient);
  private readonly decisions = inject(DecisionRecordsService);
  private readonly cache = new Map<string, Observable<unknown>>();

  /** Token analysis drill-down of one card; null when the API has no record of it. */
  cardDetail(project: string, jobId: string): Observable<TokenAnalysisCardDetail | null> {
    return this.cached(`card:${project}/${jobId}`, () => this.http.get<TokenAnalysisCardDetail>(
      `/api/projects/${encodeURIComponent(project)}/token-usage/analysis/cards/${encodeURIComponent(jobId)}`,
    ).pipe(map(detail => detail?.card && Array.isArray(detail.card.slices) ? detail : null)));
  }

  /** Cards of one project with usage in the median window; null when unavailable. */
  projectCards(project: string): Observable<readonly TokenAnalysisCard[] | null> {
    return this.cached(`cards:${project}`, () =>
      this.http.get<TokenAnalysisResponse>('/api/workspace/tokens/analysis', {
        params: new HttpParams().set('days', String(MEDIAN_WINDOW_DAYS)).set('project', project),
      }).pipe(map(response => Array.isArray(response?.cards) ? response.cards : null)));
  }

  /** One decision record; null when it is missing or not readable. */
  decision(id: string): Observable<InspectedDecision | null> {
    return this.cached(`decision:${id.toUpperCase()}`, () => this.decisions.read(id).pipe(map(record =>
      record?.id && Array.isArray(record.options) && Array.isArray(record.deciders) && Array.isArray(record.timeline)
        ? record : null)));
  }

  /** Cost of one decision; null when the ledger is unavailable. */
  decisionCost(id: string): Observable<InspectedDecisionCost | null> {
    return this.cached(`decision-cost:${id.toUpperCase()}`, () => this.decisions.cost(id).pipe(map(cost =>
      cost?.making && cost.waiting && cost.consequences ? cost : null)));
  }

  /** A null answer (an unknown or malformed response) counts as a failure and is asked again next time. */
  private cached<T>(key: string, load: () => Observable<T | null>): Observable<T | null> {
    const hit = this.cache.get(key) as Observable<T | null> | undefined;
    if (hit) return hit;
    const forget = () => this.cache.delete(key);
    const request = defer(load).pipe(
      tap(value => { if (value == null) forget(); }),
      catchError(() => { forget(); return of(null); }),
      shareReplay({ bufferSize: 1, refCount: false }),
    );
    this.cache.set(key, request);
    return request;
  }
}

import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, ReplaySubject, catchError, map, of, share, tap, timer } from 'rxjs';
import type { DossierDecisionReference, DossierItemIndex } from './dossier-item-reference.util';

/** New cards for a slice appear within this time without a reload. */
const INDEX_TTL_MS = 120_000;

interface CachedIndex { at: number; request: Observable<DossierItemIndex | null> }

/** Frequent document mutations share one failure. Only a later scan can start a retry. */
function shareReferenceRead<T>() {
  return share<T>({
    connector: () => new ReplaySubject<T>(1),
    resetOnComplete: false,
    resetOnRefCountZero: false,
    resetOnError: () => timer(5_000),
  });
}

/**
 * Loads the Dossier item resolver once per project and the decisions of a
 * Dossier once per session (AGT-4756). A failed read resolves to nothing, so
 * the text stays plain rather than breaking the view.
 */
@Injectable({ providedIn: 'root' })
export class DossierItemReferenceService {
  private readonly http = inject(HttpClient);
  private readonly indexes = new Map<string, CachedIndex>();
  private readonly decisionRequests = new Map<string, Observable<readonly DossierDecisionReference[]>>();
  private readonly decisionResults = new Map<string, readonly DossierDecisionReference[]>();

  index(projectName: string): Observable<DossierItemIndex | null> {
    const key = projectName.toLowerCase();
    const cached = this.indexes.get(key);
    if (cached && Date.now() - cached.at < INDEX_TTL_MS) return cached.request;
    const request = this.http
      .get<DossierItemIndex>(`/api/projects/${encodeURIComponent(projectName)}/dossier-item-references`)
      .pipe(
        map(index => index ?? null),
        shareReferenceRead(),
        catchError(() => of(null)),
      );
    this.indexes.set(key, { at: Date.now(), request });
    return request;
  }

  /** Decisions already loaded, keyed by Dossier id, for one project. */
  loadedDecisions(projectName: string): ReadonlyMap<string, readonly DossierDecisionReference[]> {
    const prefix = `${projectName.toLowerCase()}\u001f`;
    const result = new Map<string, readonly DossierDecisionReference[]>();
    for (const [key, decisions] of this.decisionResults) {
      if (key.startsWith(prefix)) result.set(key.slice(prefix.length), decisions);
    }
    return result;
  }

  decisions(projectName: string, dossierId: string): Observable<readonly DossierDecisionReference[]> {
    const key = `${projectName.toLowerCase()}\u001f${dossierId}`;
    let request = this.decisionRequests.get(key);
    if (!request) {
      request = this.http
        .get<DossierDecisionReference[]>(
          `/api/projects/${encodeURIComponent(projectName)}/workbenches/${encodeURIComponent(dossierId)}/decision-references`)
        .pipe(
          map(items => items ?? []),
          tap(items => this.decisionResults.set(key, items)),
          shareReferenceRead(),
          catchError(() => of([])),
        );
      this.decisionRequests.set(key, request);
    }
    return request;
  }
}

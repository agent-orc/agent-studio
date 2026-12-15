import { HttpClient } from '@angular/common/http';
import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { BehaviorSubject, Observable, of, shareReplay, catchError, map, switchMap, take, tap } from 'rxjs';
import type { WorkbenchOverview } from '../models/project-docs.model';
import { EMPTY_DOSSIER_INDEX, buildDossierIndex, type DossierIndex } from './dossier-reference.util';
import { JobsHubClient } from './jobs-hub-client.service';

/**
 * The Dossier catalogue every reference surface resolves against.
 *
 * One workspace-wide read of the existing overview projection (it already
 * carries id, key, title, status, project, and entry path, history included)
 * backs the resolver for prose, review documents, prompts, activity, the Wiki,
 * and search. Surfaces never fetch per mention.
 */
@Injectable({ providedIn: 'root' })
export class DossierCatalogueService {
  private readonly http = inject(HttpClient);
  private readonly hub = inject(JobsHubClient);
  private readonly revision = new BehaviorSubject(0);
  private request: Observable<WorkbenchOverview> | null = null;
  private readonly currentOverview = signal<WorkbenchOverview | null>(null);
  readonly overview = this.currentOverview.asReadonly();
  readonly index = computed(() => buildDossierIndex(this.overview()?.items ?? []));

  constructor() {
    let lastRevision = this.hub.workbenchCatalogueRevision();
    effect(() => {
      const revision = this.hub.workbenchCatalogueRevision();
      if (revision === lastRevision) return;
      lastRevision = revision;
      untracked(() => this.invalidate());
    });
  }

  /** Overview and reference readers share one request per catalogue revision. */
  getOverview(): Observable<WorkbenchOverview> {
    return this.revision.pipe(
      switchMap(revision => this.request ??= this.http.get<WorkbenchOverview>('/api/workbenches').pipe(
        tap(overview => {
          if (revision === this.revision.value) this.currentOverview.set(overview);
        }),
        shareReplay({ bufferSize: 1, refCount: false }),
      )),
      take(1),
    );
  }

  ensureLoaded(): Observable<DossierIndex> {
    return this.getOverview().pipe(
      map(() => this.index()),
      // A denied or failed read leaves every mention as plain text, which is
      // exactly the pre-chip rendering; it must never break the document.
      catchError(() => of(EMPTY_DOSSIER_INDEX)),
    );
  }

  /** Reload a used catalogue so links already on screen update as well. */
  invalidate(): void {
    if (!this.request) return;
    this.request = null;
    this.revision.next(this.revision.value + 1);
    this.ensureLoaded().subscribe();
  }
}

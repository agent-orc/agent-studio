import { HttpClient } from '@angular/common/http';
import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { BehaviorSubject, Observable, of, shareReplay, catchError, map, switchMap, take, tap } from 'rxjs';
import type { WorkbenchOverview } from '../models/project-docs.model';
import { EMPTY_DOSSIER_INDEX, buildDossierIndex, dossierList, type DossierIndex, type DossierList } from './dossier-reference.util';
import { JobsHubClient } from './jobs-hub-client.service';

/**
 * The Dossier catalogue every reference surface resolves against.
 *
 * Every page reads the small workspace-wide list (`view=index`, AGT-5641): it
 * backs the sidebar and decision counts and the resolver for prose, review
 * documents, prompts, activity, the Wiki, and search. Surfaces never fetch per
 * mention. The full overview is a second read that only a page with a list of
 * Dossiers makes. Both have one shared request per catalogue revision.
 */
@Injectable({ providedIn: 'root' })
export class DossierCatalogueService {
  private readonly http = inject(HttpClient);
  private readonly hub = inject(JobsHubClient);
  private readonly revision = new BehaviorSubject(0);
  private listRequest: Observable<DossierList> | null = null;
  private overviewRequest: Observable<WorkbenchOverview> | null = null;
  private readonly currentList = signal<DossierList | null>(null);
  private readonly droppedOverview = signal(false);
  /** A change dropped the full overview; the page that shows it reads it again. */
  readonly overviewDropped = this.droppedOverview.asReadonly();
  private readonly currentOverview = signal<WorkbenchOverview | null>(null);
  /** The small list; null until it was read. */
  readonly list = this.currentList.asReadonly();
  /** The full overview; null until a page asked for it. */
  readonly overview = this.currentOverview.asReadonly();
  readonly index = computed(() => buildDossierIndex(this.list()?.items ?? []));

  constructor() {
    let lastRevision = this.hub.workbenchCatalogueRevision();
    effect(() => {
      const revision = this.hub.workbenchCatalogueRevision();
      if (revision === lastRevision) return;
      lastRevision = revision;
      untracked(() => this.invalidate());
    });
  }

  /** Counts and reference readers share one request per catalogue revision. */
  getList(): Observable<DossierList> {
    return this.revision.pipe(
      switchMap(revision => this.listRequest ??= this.http.get<DossierList>('/api/workbenches', { params: { view: 'index' } }).pipe(
        map(dossierList),
        tap(list => {
          if (revision === this.revision.value) this.currentList.set(list);
        }),
        shareReplay({ bufferSize: 1, refCount: false }),
      )),
      take(1),
    );
  }

  /** The full answer, for a page that shows the Dossiers themselves. */
  getOverview(): Observable<WorkbenchOverview> {
    this.droppedOverview.set(false);
    return this.revision.pipe(
      switchMap(revision => this.overviewRequest ??= this.http.get<WorkbenchOverview>('/api/workbenches').pipe(
        tap(overview => {
          if (revision === this.revision.value) this.currentOverview.set(overview);
        }),
        shareReplay({ bufferSize: 1, refCount: false }),
      )),
      take(1),
    );
  }

  ensureLoaded(): Observable<DossierIndex> {
    return this.getList().pipe(
      map(() => this.index()),
      // A denied or failed read leaves every mention as plain text, which is
      // exactly the pre-chip rendering; it must never break the document.
      catchError(() => of(EMPTY_DOSSIER_INDEX)),
    );
  }

  /**
   * Reload a used list so counts and links already on screen update as well.
   * The full overview is only dropped: a page that shows it reads it again.
   */
  invalidate(): void {
    const listUsed = this.listRequest !== null;
    if (!listUsed && !this.overviewRequest) return;
    this.listRequest = null;
    if (this.overviewRequest) this.droppedOverview.set(true);
    this.overviewRequest = null;
    this.revision.next(this.revision.value + 1);
    if (listUsed) this.ensureLoaded().subscribe();
  }
}

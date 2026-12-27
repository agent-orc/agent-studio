import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { Observable, Subscription, catchError, defaultIfEmpty, forkJoin, from, map, mergeMap, of, switchMap, toArray } from 'rxjs';
import { ProjectDocsService } from '../../../../../services/project-docs.service';
import { ReleasePagesService } from '../../../../release-pages';
import { documentItem, releaseItem, reportItem, type PublishedReport, type ReadingItem } from '../models/reading-item';

export type ReadingListState = 'loading' | 'ready' | 'denied' | 'offline' | 'error';

interface TeamList {
  readonly instances?: readonly { readonly instanceId?: string; readonly teamMemberId: string; readonly displayName?: string; readonly name?: string }[];
  readonly teamMembers: readonly { readonly id: string; readonly title: string }[];
}

interface NamedReport {
  readonly report: PublishedReport;
  readonly member: string | null;
}

const REPORT_DAYS = 7;
const PARALLEL_READS = 4;

/** An unreachable server, as opposed to one that answered with an error. */
export function isOffline(error: unknown): boolean {
  return error instanceof HttpErrorResponse && error.status === 0;
}

/**
 * The Read page's list: the brief document list, then the release pages of
 * every project and the published reports of team members. The last two come
 * from their own routes; one the person may not read adds nothing.
 */
@Injectable({ providedIn: 'root' })
export class ReadingListStore {
  private readonly http = inject(HttpClient);
  private readonly docs = inject(ProjectDocsService);
  private readonly releasePages = inject(ReleasePagesService);

  private readonly documents = signal<readonly ReadingItem[] | null>(null);
  private readonly extras = signal<readonly ReadingItem[]>([]);
  private readonly failure = signal<Exclude<ReadingListState, 'loading' | 'ready'> | null>(null);
  readonly items = computed(() => [...this.documents() ?? [], ...this.extras()]);
  /** A list that was loaded once stays on the screen when a later refresh fails. */
  readonly state = computed<ReadingListState>(() => this.documents() ? 'ready' : this.failure() ?? 'loading');
  /** Release pages or reports exist that could not be read. */
  readonly extrasFailed = signal(false);
  private running: Subscription | null = null;

  /** Reads the list again; the old one stays visible until the new one is there. */
  refresh(): void {
    this.running?.unsubscribe();
    this.failure.set(null);
    let answered = false;
    this.running = this.docs.getWorkbenchBrief().pipe(
      switchMap(brief => {
        answered = true;
        this.documents.set(brief.projects.flatMap(project => project.documents.map(document => documentItem(project, document))));
        return this.readExtras(brief.projects);
      }),
    ).subscribe({
      next: extras => {
        this.extras.set(extras.flatMap(part => part ?? []));
        this.extrasFailed.set(extras.includes(null));
      },
      error: error => this.failure.set(isOffline(error) ? 'offline'
        : error instanceof HttpErrorResponse && error.status === 403 ? 'denied' : 'error'),
      // The shell stops reads a limited account may not make; they end without an answer.
      complete: () => { if (!answered) this.failure.set('denied'); },
    });
  }

  ensureLoaded(): void {
    if (this.documents() === null && (this.running === null || this.running.closed)) this.refresh();
  }

  /** The document of an address; project and document may be named by id, name or key. */
  find(project: string, document: string): ReadingItem | null {
    return this.items().find(item => item.document && item.project
      && (item.project.id === project || item.project.name === project)
      && (item.document.id === document || item.document.key === document)) ?? null;
  }

  /** One published report with the name of its author; null when there is none with this id. */
  report(workspaceId: string, id: string): Observable<NamedReport | null> {
    return this.reports(workspaceId, report => report.id === id).pipe(map(rows => rows[0] ?? null));
  }

  private reports(workspaceId: string, wanted: (report: PublishedReport) => boolean): Observable<NamedReport[]> {
    const root = `/api/workspaces/${encodeURIComponent(workspaceId)}/team-members`;
    return this.http.get<PublishedReport[]>(`${root}/reports`).pipe(
      map(reports => reports.filter(report => report.state === 'published' && wanted(report))),
      switchMap(reports => reports.length === 0 ? of([]) : this.http.get<TeamList>(root).pipe(
        // A report without the name of its author is still worth reading.
        catchError(() => of<TeamList>({ teamMembers: [] })),
        map(team => reports.map(report => ({ report, member: memberName(team, report) }))),
      )),
    );
  }

  private readExtras(projects: readonly { id: string; name: string }[]): Observable<(ReadingItem[] | null)[]> {
    const releases = from(projects).pipe(
      mergeMap(project => optional(this.releasePages.list(project.id).pipe(
        map(pages => pages.map(page => releaseItem(project, page))))), PARALLEL_READS),
      toArray(),
    );
    const since = Date.now() - REPORT_DAYS * 86_400_000;
    const reports = this.http.get<{ id: string }[]>('/api/workspaces').pipe(
      switchMap(workspaces => from(workspaces).pipe(
        mergeMap(workspace => optional(this.reports(workspace.id, report => Date.parse(report.publishedAtUtc) >= since).pipe(
          map(rows => rows.map(row => reportItem(workspace.id, row.report, row.member))))), PARALLEL_READS),
        toArray(),
      )),
      catchError(error => of([mayNotRead(error) ? [] : null])),
      defaultIfEmpty([]),
    );
    return forkJoin([releases, reports]).pipe(map(parts => parts.flat()));
  }
}

/** The items of one source; an empty list when the person may not read it, null when the read failed. */
function optional(read: Observable<ReadingItem[]>): Observable<ReadingItem[] | null> {
  return read.pipe(catchError(error => of(mayNotRead(error) ? [] : null)), defaultIfEmpty([]));
}

function mayNotRead(error: unknown): boolean {
  return error instanceof HttpErrorResponse && [401, 403, 404].includes(error.status);
}

function memberName(team: TeamList, report: PublishedReport): string | null {
  const instance = team.instances?.find(candidate => candidate.instanceId !== undefined && candidate.instanceId === report.instanceId);
  return instance?.displayName || instance?.name || team.teamMembers.find(role => role.id === report.teamMemberId)?.title || null;
}

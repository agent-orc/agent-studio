import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom, forkJoin, of, type Subscription } from 'rxjs';
import { apiFilter, type Milestone, type MilestoneFilter, type MilestoneList } from '../models/milestone';

/**
 * Progress & Story state (AGT-5026): the milestone digest of one project from
 * `GET /api/projects/{project}/milestones` (AGT-5024) and the owner actions
 * seen and course correction.
 *
 * The shell sets the project (the scoped project of the header picker), so
 * the sidebar badge and the open view read the same unread count. The API
 * names the caller by actor id, which the browser cannot rebuild, so whether
 * the caller has seen a milestone is read from the `unread` filter instead of
 * `seenBy`. Neither action changes a milestone's state; after each one the
 * digest is read again, so counts come from the server only.
 */
@Injectable({ providedIn: 'root' })
export class MilestoneDigestStore {
  private readonly http = inject(HttpClient);

  private readonly projectState = signal<string | null>(null);
  private readonly filterState = signal<MilestoneFilter>('all');
  readonly project = this.projectState.asReadonly();
  readonly filter = this.filterState.asReadonly();

  /** The listed digest of the current project and filter; null before the first answer. */
  readonly list = signal<MilestoneList | null>(null);
  private readonly unread = signal<ReadonlySet<string>>(new Set());
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);
  /** Milestone ids with a seen or course correction request in flight. */
  readonly pending = signal<ReadonlySet<string>>(new Set());
  /** The last failed action per milestone id. */
  readonly actionErrors = signal<Readonly<Record<string, string>>>({});

  /** Unread milestones of the whole project for the caller; the API keeps it the same under every filter. */
  readonly unreadCount = computed(() => this.list()?.summary.unreadCount ?? 0);

  private request: Subscription | null = null;
  private generation = 0;

  /** Show another project; the filter starts again at all. */
  setProject(project: string | null): void {
    if (project === this.projectState()) return;
    this.projectState.set(project);
    this.filterState.set('all');
    this.list.set(null);
    this.unread.set(new Set());
    this.actionErrors.set({});
    this.reload();
  }

  setFilter(filter: MilestoneFilter): void {
    if (filter === this.filterState()) return;
    this.filterState.set(filter);
    this.reload();
  }

  isUnread(id: string): boolean {
    return this.unread().has(id);
  }

  /** Read the digest of the current project and filter again; a newer read cancels an older one. */
  reload(): void {
    this.request?.unsubscribe();
    const project = this.projectState();
    const generation = ++this.generation;
    if (!project) {
      this.loading.set(false);
      this.error.set(null);
      this.list.set(null);
      return;
    }
    const filter = apiFilter(this.filterState());
    this.loading.set(true);
    this.request = forkJoin({
      list: this.read(project, filter),
      unread: filter === 'unread' ? of(null) : this.read(project, 'unread'),
    }).subscribe({
      next: ({ list, unread }) => {
        if (generation !== this.generation) return;
        this.list.set(list);
        this.unread.set(new Set((unread ?? list).milestones.map(milestone => milestone.id)));
        this.error.set(null);
        this.loading.set(false);
      },
      error: (failure: unknown) => {
        if (generation !== this.generation) return;
        this.error.set(errorText(failure, 'The milestones could not be loaded.'));
        this.loading.set(false);
      },
    });
  }

  /** `POST .../seen` for the calling user; true when the server stored it. */
  markSeen(id: string): Promise<boolean> {
    return this.act(id, project => this.http.post<Milestone>(`${milestonesPath(project)}/${encodeURIComponent(id)}/seen`, null),
      'The milestone could not be marked as seen.');
  }

  /** `POST .../course-corrections`; true when the server stored it. */
  correctCourse(id: string, text: string): Promise<boolean> {
    const trimmed = text.trim();
    if (!trimmed) return Promise.resolve(false);
    return this.act(id, project => this.http.post<Milestone>(
      `${milestonesPath(project)}/${encodeURIComponent(id)}/course-corrections`, { text: trimmed }),
    'The course correction could not be sent.');
  }

  private async act(id: string, send: (project: string) => ReturnType<HttpClient['post']>, failure: string): Promise<boolean> {
    const project = this.projectState();
    if (!project || this.pending().has(id)) return false;
    this.pending.update(ids => new Set(ids).add(id));
    this.actionErrors.update(errors => withoutKey(errors, id));
    try {
      await firstValueFrom(send(project));
      return true;
    } catch (error) {
      if (project === this.projectState()) this.actionErrors.update(errors => ({ ...errors, [id]: errorText(error, failure) }));
      return false;
    } finally {
      this.pending.update(ids => { const next = new Set(ids); next.delete(id); return next; });
      if (project === this.projectState()) this.reload();
    }
  }

  private read(project: string, filter: string | null) {
    const params = filter ? new HttpParams().set('filter', filter) : undefined;
    return this.http.get<MilestoneList>(milestonesPath(project), { params });
  }
}

function milestonesPath(project: string): string {
  return `/api/projects/${encodeURIComponent(project)}/milestones`;
}

function withoutKey(errors: Readonly<Record<string, string>>, id: string): Readonly<Record<string, string>> {
  const next = { ...errors };
  delete next[id];
  return next;
}

function errorText(failure: unknown, fallback: string): string {
  if (failure instanceof HttpErrorResponse) {
    const message = typeof failure.error?.message === 'string' ? failure.error.message.trim() : '';
    if (message) return message;
    if (failure.status === 403) return `${fallback} This session may not do that.`;
  }
  return fallback;
}

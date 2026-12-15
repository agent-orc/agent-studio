import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom, forkJoin, map, of, type Observable, type Subscription } from 'rxjs';
import { readEachProject, sameProjects } from '../../../core/workspace/per-project-reads';
import { apiFilter, mergeMilestoneLists, type Milestone, type MilestoneFilter, type MilestoneList } from '../models/milestone';

/**
 * Progress & Story state (AGT-5026): the milestone digest of one project from
 * `GET /api/projects/{project}/milestones` (AGT-5024) and the owner actions
 * seen and course correction.
 *
 * The shell sets the project (the scoped project of the header picker), so
 * the sidebar badge and the open view read the same unread count. With All
 * projects the shell sets the projects of the header workspace instead, and
 * the digest is their digests merged (AGT-5116). The API
 * names the caller by actor id, which the browser cannot rebuild, so whether
 * the caller has seen a milestone is read from the `unread` filter instead of
 * `seenBy`. Neither action changes a milestone's state; after each one the
 * digest is read again, so counts come from the server only.
 */
@Injectable({ providedIn: 'root' })
export class MilestoneDigestStore {
  private readonly http = inject(HttpClient);

  private readonly projectState = signal<string | null>(null);
  /** The projects of the workspace-wide digest; empty while one project is shown. */
  private readonly projectsState = signal<readonly string[]>([]);
  private readonly filterState = signal<MilestoneFilter>('all');
  readonly project = this.projectState.asReadonly();
  readonly projects = this.projectsState.asReadonly();
  /** True while the digest merges the projects of the header workspace. */
  readonly workspace = computed(() => !this.projectState() && this.projectsState().length > 0);
  /** Projects of the workspace-wide digest whose milestones could not be read. */
  readonly failedProjects = signal<readonly string[]>([]);
  /** The project each listed milestone was read from, for its actions. */
  private milestoneProjects = new Map<string, string>();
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
    if (project === this.projectState() && !this.projectsState().length) return;
    this.projectState.set(project);
    this.projectsState.set([]);
    this.resetDigest();
  }

  /** Show the projects of the header workspace together; the filter starts again at all. */
  setWorkspace(projects: readonly string[]): void {
    if (!this.projectState() && sameProjects(projects, this.projectsState())) return;
    this.projectState.set(null);
    this.projectsState.set([...projects]);
    this.resetDigest();
  }

  private resetDigest(): void {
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
    const projects = project ? [project] : this.projectsState();
    const generation = ++this.generation;
    if (!projects.length) {
      this.loading.set(false);
      this.error.set(null);
      this.failedProjects.set([]);
      this.list.set(null);
      return;
    }
    const filter = apiFilter(this.filterState());
    this.loading.set(true);
    const digest = project ? this.readDigest(project, filter).pipe(map(read => ({ reads: [{ project, value: read }], failed: false })))
      : readEachProject(projects, name => this.readDigest(name, filter)).pipe(map(reads => ({ reads, failed: reads.every(read => !read.value) })));
    this.request = digest.subscribe({
      next: ({ reads, failed }) => {
        if (generation !== this.generation) return;
        if (failed) {
          this.error.set('The milestones could not be loaded.');
          this.loading.set(false);
          return;
        }
        const answered = reads.flatMap(read => read.value ? [{ project: read.project, ...read.value }] : []);
        this.milestoneProjects = new Map(answered.flatMap(read => read.list.milestones.map(milestone => [milestone.id, read.project] as const)));
        this.list.set(project ? answered[0].list : mergeMilestoneLists(answered.map(read => read.list)));
        this.unread.set(new Set(answered.flatMap(read => (read.unread ?? read.list).milestones.map(milestone => milestone.id))));
        this.failedProjects.set(reads.filter(read => !read.value).map(read => read.project));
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
    const project = this.projectState() ?? this.milestoneProjects.get(id) ?? null;
    const digest = this.digestKey();
    if (!project || this.pending().has(id)) return false;
    this.pending.update(ids => new Set(ids).add(id));
    this.actionErrors.update(errors => withoutKey(errors, id));
    try {
      await firstValueFrom(send(project));
      return true;
    } catch (error) {
      if (digest === this.digestKey()) this.actionErrors.update(errors => ({ ...errors, [id]: errorText(error, failure) }));
      return false;
    } finally {
      this.pending.update(ids => { const next = new Set(ids); next.delete(id); return next; });
      if (digest === this.digestKey()) this.reload();
    }
  }

  /** Names the digest on screen, so an action answered after a switch leaves the new digest alone. */
  private digestKey(): string {
    return this.projectState() ?? `workspace:${this.projectsState().join('\n')}`;
  }

  /** One project's listed milestones and, unless the filter is unread, its unread ones. */
  private readDigest(project: string, filter: string | null): Observable<{ list: MilestoneList; unread: MilestoneList | null }> {
    return forkJoin({
      list: this.read(project, filter),
      unread: filter === 'unread' ? of(null) : this.read(project, 'unread'),
    });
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

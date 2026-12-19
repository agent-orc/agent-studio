import { Injectable, OnDestroy, computed, signal, inject, untracked } from '@angular/core';
import { Subscription, type Observable } from 'rxjs';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import type {
  GitFileChange,
  GitStatus,
  TaskCommitDetail,
  TaskCommitInfo,
  TaskProvenanceView,
} from '../../../features/git';
import { TaskService } from '../../../services/task.service';
import type { CodeReviewListEntry } from '../../../services/task.service';
import { ErrorDialogService } from '../../../services/error-dialog.service';
import {
  setVisibleInterval,
  clearVisibleInterval,
  VisibleIntervalHandle,
} from '../../../utils/visible-interval';
import { isGitFactsWarming } from '../../../utils/git-facts-warming';

/** Shown when a commit diff object is still being written by the Git fact producer (AGT-3323). */
export const DIFF_WARMING_TEXT = '(The diff is still being prepared. Select the file again in a moment.)';

/**
 * Longest time the git-dependent acceptance primary waits for the provenance
 * reply (AGT-3621). The computed integration field already decides whether
 * Accept may act; provenance only refines the status wording, so a slow or
 * stuck graph read must not hold the button past the 10 s pending contract.
 */
export const PROVENANCE_WAIT_MS = 8000;

type GitRead = 'status' | 'commitFiles' | 'diff' | 'preview' | 'reviews' | 'provenance';

type GitRef =
  | { readonly kind: 'worktree' }
  | { readonly kind: 'commit'; readonly sha: string }
  | { readonly kind: 'aggregate'; readonly range: string; readonly previewSha: string | null }
  | { readonly kind: 'chain'; readonly range: string };

interface GitReadContext {
  readonly taskId: string;
  readonly taskKey: string;
  readonly watchPath: string;
  readonly ref: GitRef;
  readonly path: string | null;
}

interface GitReadIdentity extends GitReadContext {
  readonly generation: number;
}

/**
 * Owns the Git pane state and API calls for a single job-detail
 * instance: working-tree status, the currently-selected diff path and
 * its body, the commit-message draft, and the generate/commit progress
 * flags.
 *
 * Provided locally on TaskDetailComponent. The component supplies the
 * current `TaskInfo` (via setJob) and the service drives all backend
 * traffic + signals from there.
 */
@Injectable()
export class GitPaneService implements OnDestroy {
  private jobService = inject(TaskService);
  private errorDialog = inject(ErrorDialogService);

  readonly status = signal<GitStatus | null>(null);
  readonly loading = signal(false);
  readonly selectedDiffPath = signal<string | null>(null);
  readonly diffText = signal<string>('');

  // --- md/html preview (AGT-2008) --------------------------------------
  // The git-pane can render a changed .md/.html file as a formatted preview
  // instead of its diff. Content is fetched lazily the first time the preview
  // is shown for a path, from the same ref the diff came from (working tree,
  // the selected commit, or - in the aggregated view - the newest task
  // commit) so the preview matches what the diff shows.
  readonly previewContent = signal<string | null>(null);
  readonly previewLoading = signal(false);
  readonly previewError = signal<string | null>(null);
  readonly previewIsBinary = signal(false);
  private readonly PREVIEW_CACHE_LIMIT = 16;
  private previewCache = new Map<string, { content: string; isBinary: boolean }>();
  readonly commitMessage = signal('');
  readonly committing = signal(false);
  readonly generatingMsg = signal(false);

  /**
   * Small LRU diff cache keyed by task, Git ref and path. Selecting a file in
   * the tree fires a backend `git diff` / `git show` round-trip; without
   * a cache, clicking back-and-forth across files repeatedly pays the
   * network cost and the diff2html re-render. The cache invalidates
   * whenever `setJob` is called for a different job, when the working
   * tree refreshes (`refresh()` resets the worktree slice), and on
   * commit (history changes). 32 entries keeps memory bounded for the
   * largest realistic change sets.
   */
  private readonly DIFF_CACHE_LIMIT = 32;
  private diffCache = new Map<string, string>();
  private cacheGet(key: string): string | undefined {
    const v = this.diffCache.get(key);
    if (v !== undefined) {
      // Touch LRU order.
      this.diffCache.delete(key);
      this.diffCache.set(key, v);
    }
    return v;
  }
  private cachePut(key: string, value: string): void {
    if (this.diffCache.has(key)) this.diffCache.delete(key);
    this.diffCache.set(key, value);
    while (this.diffCache.size > this.DIFF_CACHE_LIMIT) {
      const oldest = this.diffCache.keys().next().value;
      if (oldest === undefined) break;
      this.diffCache.delete(oldest);
    }
  }
  private invalidateWorktreeCaches(): void {
    for (const cache of [this.diffCache, this.previewCache]) {
      for (const key of cache.keys()) {
        if (key.startsWith('worktree|')) cache.delete(key);
      }
    }
  }

  // Commit-history view: when the task has an auto-commit recorded, the
  // pane switches from "live working tree" to "what this task changed".
  // That data survives future work in the repo and is what the user wants
  // to see when reviewing a finished task.
  readonly commitDetail = signal<TaskCommitDetail | null>(null);

  /**
   * User-triggered code-review artifacts for this task (newest first),
   * mirroring the Code Review tab's listing. Loaded lazily when the job is
   * set / gains a commit so the commit view can surface a compact rating
   * badge on the commit line (AGT-1995). Silent on error: the badge simply
   * stays hidden, it is never load-bearing for the diff/commit flow.
   */
  readonly codeReviews = signal<CodeReviewListEntry[]>([]);

  /**
   * The most recent code review whose reviewed commit matches the commit the
   * detail view is currently showing, or `null` when none matches (or when
   * the aggregated "all commits" view is active, which has no single commit
   * line). Drives the commit-row rating badge + its "jump to Code Review"
   * click.
   */
  readonly commitReview = computed<CodeReviewListEntry | null>(() => {
    const sha = this.commitDetail()?.commit?.sha ?? null;
    if (!sha) return null;
    return this.codeReviews().find((r) => reviewMatchesSha(r.commit, sha)) ?? null;
  });

  /**
   * Commit-provenance & landed-state (ASS-1724): the live, graph-derived view
   * of where this task's work lives (task/<id> -> develop -> main) plus
   * per-commit branch membership. Loaded lazily when the job is set / changes;
   * recomputed by the backend on every fetch so it never lies about how far
   * develop / main have advanced.
   */
  readonly provenance = signal<TaskProvenanceView | null>(null);

  /**
   * Whether the graph-derived provenance has resolved (success OR error) for the
   * currently-open job. Starts `false` on every job change and flips `true` the
   * first time `loadProvenance()` settles. Git-dependent UI (the detail-header
   * "Merge into Develop" / "Accept" acceptance primary) reads this to stay
   * disabled + show a loading state until the branch/merge truth is known, so a
   * still-loading `provenance() === null` no longer renders as an actionable
   * "not yet merged" button that later flips to "already merged" (AGT-2006).
   * A same-job refresh that re-pulls provenance leaves this `true` so the
   * acceptance primary does not flicker back into a skeleton on every poll.
   */
  readonly provenanceLoaded = signal(false);
  /** Job and chain signature of the last provenance request, so a repeated ask does not refetch. */
  private provenanceRequestKey: string | null = null;
  private provenanceWaitTimer: ReturnType<typeof setTimeout> | null = null;

  /**
   * True only while a provenance request for the open job is in flight. A
   * hidden git pane defers that request, so waiting on `provenanceLoaded` alone
   * kept "Accept" disabled until the pane was opened (AGT-3625). The acceptance
   * primary waits while this is true and `provenanceLoaded` is still false, so
   * the wait stays bounded by `PROVENANCE_WAIT_MS` (AGT-3621).
   */
  readonly provenanceLoading = signal(false);

  /**
   * Ordered chain of commits attributed to this task (oldest -&gt; newest).
   * Mirrors <c>TaskInfo.commits</c>; surfaces an in-memory list so the
   * git-pane can render a multi-commit strip and let the user pick which
   * commit's detail to display.
   */
  readonly commitChain = signal<TaskCommitInfo[]>([]);
  /** Commits still expected to land, excluding replaced delivery rounds. */
  readonly activeCommitChain = computed<TaskCommitInfo[]>(() =>
    this.commitChain().filter((commit) => !isSuperseded(commit)),
  );
  /**
   * SHA of the commit the detail view is filtered to. `null` is the
   * default for multi-commit tasks and means "all commits aggregated":
   * the file list + per-file diffs are combined across every commit
   * attributed to the task. A non-null SHA filters the view down to that
   * single commit. Single-commit tasks pin this to their one SHA (no
   * filter is offered).
   */
  readonly selectedCommitSha = signal<string | null>(null);

  /**
   * File list aggregated across every commit attributed to this task.
   * Populated only while {@link isAggregate} is active; the single-commit
   * file list lives on {@link commitDetail}.
   */
  readonly aggregateFiles = signal<GitFileChange[]>([]);
  /** Only a completed file read can establish that a commit has no files. */
  readonly commitFilesState = signal<'idle' | 'loading' | 'error' | 'loaded'>('idle');

  /** Commit-history view is active whenever the task carries any commit. */
  readonly viewMode = computed<'commit' | 'worktree'>(() =>
    this.commitChain().length > 0 ? 'commit' : 'worktree',
  );

  /**
   * True when the detail view shows the combined diff across all task
   * commits. Only reachable for multi-commit tasks; a lone commit always
   * renders as itself so the redundant "all = the one commit" filter is
   * never shown.
   */
  readonly isAggregate = computed<boolean>(
    () => this.activeCommitChain().length > 1 && this.selectedCommitSha() === null,
  );

  /** Files backing the commit-mode tree: aggregated set, or the single commit's. */
  readonly commitFiles = computed<GitFileChange[]>(() =>
    this.isAggregate() ? this.aggregateFiles() : this.commitDetail()?.files ?? [],
  );

  private currentJob: TaskInfo | null = null;
  private readGeneration = 0;
  private worktreeRefreshGeneration = 0;
  private readonly reads = new Map<GitRead, {
    readonly identity: GitReadIdentity;
    readonly subscription: Subscription;
  }>();
  private refreshTimer: VisibleIntervalHandle | null = null;
  private resourcesPending = false;

  private selectedRef(): GitRef {
    if (this.viewMode() === 'worktree') return { kind: 'worktree' };
    const sha = this.selectedCommitSha();
    return sha === null
      ? { kind: 'aggregate', range: commitChainSignature(this.commitChain()), previewSha: this.newestCommitSha() }
      : { kind: 'commit', sha };
  }

  private readContext(ref: GitRef, path: string | null = null): GitReadContext | null {
    const info = this.currentJob;
    return info ? { taskId: info.id, taskKey: info.taskKey, watchPath: info.watchPath, ref, path } : null;
  }

  private chainContext(): GitReadContext | null {
    return this.readContext({ kind: 'chain', range: commitChainSignature(this.commitChain()) });
  }

  private read<T>(
    kind: GitRead,
    context: GitReadContext,
    source: Observable<T>,
    handlers: { next: (value: T, identity: GitReadIdentity) => void; error: (error: unknown) => void },
  ): void {
    this.cancelReads(kind);
    const identity: GitReadIdentity = { ...context, generation: ++this.readGeneration };
    const subscription = new Subscription();
    this.reads.set(kind, { identity, subscription });
    // Navigation removes the affected slots before unsubscribing. A replacement
    // owns the slot even if it targets the same task, ref and file.
    const isCurrent = () => this.reads.get(kind)?.identity.generation === identity.generation;
    const request = source.subscribe({
      next: value => { if (isCurrent()) handlers.next(value, identity); },
      error: error => { if (isCurrent()) handlers.error(error); },
    });
    request.add(() => { if (isCurrent()) this.reads.delete(kind); });
    subscription.add(request);
  }

  private cancelReads(...kinds: GitRead[]): void {
    for (const kind of kinds.length ? kinds : this.reads.keys()) {
      const read = this.reads.get(kind);
      this.reads.delete(kind);
      read?.subscription.unsubscribe();
    }
  }

  private canCache(identity: GitReadIdentity): boolean {
    return identity.ref.kind !== 'worktree' || identity.generation > this.worktreeRefreshGeneration;
  }

  /** Start polling git status every `intervalMs` ms. No-op if already running. */
  startAutoRefresh(intervalMs = 5000): void {
    if (this.refreshTimer) return;
    this.refreshTimer = setVisibleInterval(() => {
      // In commit mode the displayed snapshot is historical — polling the
      // working tree would just churn for nothing.
      if (this.viewMode() === 'commit') return;
      if (!this.loading() && !this.committing() && !this.generatingMsg()) {
        this.refresh();
      }
    }, intervalMs);
  }

  /** Stop the auto-refresh polling loop. */
  stopAutoRefresh(): void {
    if (this.refreshTimer) {
      clearVisibleInterval(this.refreshTimer);
      this.refreshTimer = null;
    }
  }

  ngOnDestroy(): void {
    this.currentJob = null;
    this.cancelReads();
    this.stopAutoRefresh();
    this.clearProvenanceWait();
  }

  /**
   * Tell the service which job is currently displayed. Resets the pane
   * state when the job actually changes; same-job calls are no-ops so
   * we don't blow away in-flight selections.
   *
   * The task detail calls this from an effect. The pane state it reads is
   * untracked: a same-job refresh of a commit-less card writes a fresh empty
   * chain, which would otherwise re-run that effect forever (AGT-3096).
   */
  setJob(info: TaskInfo | null | undefined, visible = true): void {
    untracked(() => {
      this.applyJob(info, visible);
      // AGT-3621: the Human Review Accept waits for provenance, so it loads
      // even while the Git pane stays closed (closed is the default layout).
      if (info?.state === TaskState.HumanReview) this.ensureProvenance();
    });
  }

  private applyJob(info: TaskInfo | null | undefined, visible: boolean): void {
    if (info && sameJobIdentity(this.currentJob, info)) {
      const oldChainSignature = commitChainSignature(this.commitChain());
      this.currentJob = info;
      const chain = info.commits ?? (info.commit ? [info.commit] : []);
      this.commitChain.set(chain);
      // The auto-commit lands on the progress→review transition, so a
      // refresh of the same job can flip from "no commit" to "has commit".
      // Load the snapshot lazily when that happens. Also reload when a
      // new commit lands on the chain (continue-mode follow-up, recovery
      // commit, operator-driven steer).
      const chainChanged = oldChainSignature !== commitChainSignature(chain);
      if (chainChanged) {
        this.cancelReads();
        this.loading.set(false);
        this.provenance.set(null);
        this.provenanceLoading.set(false);
        this.provenanceRequestKey = null;
        this.codeReviews.set([]);
        this.resetCommitFiles();
        this.invalidateWorktreeCaches();
        if (!visible) {
          this.resourcesPending = true;
          if (info.state === TaskState.HumanReview) this.loadProvenance();
          else this.clearProvenanceWait();
        }
      }
      if (visible && this.resourcesPending) {
        this.resourcesPending = false;
        this.applyCommitDefault(chain);
        this.ensureProvenance();
        this.loadCodeReviews();
      } else if (chainChanged && visible) {
        this.applyCommitDefault(chain);
        // A new commit (or a just-landed merge) can move the landed-state, so
        // re-pull the graph-derived provenance when the chain grows.
        this.loadProvenance();
        // A follow-up commit may carry a fresh code-review verdict; refresh
        // the listing so the commit-row badge tracks the new commit.
        this.loadCodeReviews();
      }
      return;
    }
    this.cancelReads();
    this.currentJob = info ?? null;
    this.resetCommitFiles();
    this.resourcesPending = !!info && !visible;
    this.status.set(null);
    this.commitMessage.set('');
    this.loading.set(false);
    this.committing.set(false);
    this.generatingMsg.set(false);
    this.provenance.set(null);
    this.provenanceLoaded.set(false);
    this.provenanceLoading.set(false);
    this.provenanceRequestKey = null;
    this.clearProvenanceWait();
    this.codeReviews.set([]);
    this.diffCache.clear();
    this.previewCache.clear();
    const chain = info?.commits ?? (info?.commit ? [info.commit] : []);
    this.commitChain.set(chain);
    if (visible) {
      this.applyCommitDefault(chain);
      this.loadProvenance();
      this.loadCodeReviews();
    } else if (info?.state === TaskState.HumanReview) {
      // Acceptance depends on landed-state provenance even while Overview is open.
      this.loadProvenance();
    }
  }

  /**
   * Load the code-review listing for the current job (newest first). Silent
   * on error - the commit-row rating badge simply stays hidden. No-op in
   * worktree-only tasks with no commit, but harmless to call regardless.
   */
  loadCodeReviews(): void {
    const context = this.chainContext();
    if (!context) return;
    this.read('reviews', context, this.jobService.listCodeReviews(context.taskId, context.watchPath), {
      // Guard the shape explicitly: the listing contract is `{ entries: [...] }`,
      // but a malformed/unexpected body (e.g. a bare array) would make
      // `resp.entries` resolve to `Array.prototype.entries` - a truthy function
      // that slips past `?? []` and then throws `.find is not a function` inside
      // the `commitReview` computed, aborting the git-pane's change-detection
      // pass and leaving the commit header half-rendered. Only trust an actual
      // array here so the rating badge stays a strictly best-effort overlay.
      next: (resp) => this.codeReviews.set(Array.isArray(resp?.entries) ? resp.entries : []),
      error: () => this.codeReviews.set([]),
    });
  }

  /**
   * Load the graph-derived commit-provenance view for the current job. Silent
   * on error (the ladder + membership strip simply stays hidden): provenance is
   * a read-only "where does this live" overlay, never load-bearing for the
   * pane's primary diff/commit flow.
   */
  loadProvenance(): void {
    const context = this.chainContext();
    if (!context) return;
    this.provenanceLoading.set(true);
    this.provenanceRequestKey = gitContextKey(context);
    // AGT-3621: bound the wait. A reply that has not settled in time releases
    // the acceptance primary; a late reply still refines the status wording.
    if (!this.provenanceLoaded() && this.provenanceWaitTimer === null) {
      this.provenanceWaitTimer = setTimeout(() => {
        this.provenanceWaitTimer = null;
        if (this.reads.has('provenance')) this.provenanceLoaded.set(true);
      }, PROVENANCE_WAIT_MS);
    }
    this.read('provenance', context, this.jobService.getTaskProvenance(context.taskId, context.watchPath), {
      // Flip the resolved flag on both settle paths: a failed load still means
      // "we are no longer waiting". Acceptance still reads target membership
      // only from the task's computed integration field.
      next: view => this.settleProvenance(view),
      error: () => this.settleProvenance(null),
    });
  }

  /**
   * Load provenance once for the current job and commit chain, also while the
   * Git pane is hidden. The detail header calls this for a card whose primary
   * depends on it (the Human Review Accept), because the pane may never open
   * and the button must not wait for it (AGT-3621).
   */
  ensureProvenance(): void {
    const context = this.chainContext();
    if (!context || this.provenanceRequestKey === gitContextKey(context)) return;
    this.loadProvenance();
  }

  private settleProvenance(view: TaskProvenanceView | null): void {
    // A reply that is not a provenance object (a stub's empty list) is no
    // provenance; the Changes pane must not fail on it (AGT-5021).
    this.provenance.set(view && typeof view === 'object' && !Array.isArray(view) ? view : null);
    this.provenanceLoaded.set(true);
    this.provenanceLoading.set(false);
    this.clearProvenanceWait();
  }

  private clearProvenanceWait(): void {
    if (this.provenanceWaitTimer === null) return;
    clearTimeout(this.provenanceWaitTimer);
    this.provenanceWaitTimer = null;
  }

  /**
   * Pick the default commit-detail view for a freshly-set chain:
   *   - empty chain  -> no commit view (worktree mode).
   *   - one commit   -> that commit (no aggregate filter is offered).
   *   - many commits -> the aggregated "all commits" diff.
   */
  private applyCommitDefault(chain: TaskCommitInfo[]): void {
    if (chain.length === 0) return;
    const active = chain.filter((commit) => !isSuperseded(commit));
    if (active.length > 1) {
      this.selectedCommitSha.set(null);
      this.loadAggregate();
    } else {
      const selected = active[0] ?? chain[chain.length - 1];
      this.selectedCommitSha.set(selected.sha);
      this.loadCommitDetail();
    }
  }

  /**
   * Switch the detail view back to the aggregated "all commits" diff.
   * No-op when already aggregated. Drops the single-commit detail so the
   * aggregate header + combined file list take over.
   */
  selectAllCommits(): void {
    if (this.selectedCommitSha() === null) return;
    this.selectedCommitSha.set(null);
    this.loadAggregate();
  }

  /**
   * Load the file list aggregated across every commit attributed to this
   * task. Default-selects the first changed file so the combined diff is
   * visible without a click.
   */
  private loadAggregate(): void {
    const context = this.readContext(this.selectedRef());
    if (!context || context.ref.kind !== 'aggregate') return;
    this.loadCommitFiles(context, null, this.jobService.getJobCommitFilesAggregate(context.taskId, context.watchPath));
  }

  /**
   * Switch the commit detail view to a specific commit on the task's
   * chain. Validates the SHA against the chain to keep this method's
   * blast radius bounded - it cannot be coaxed into loading arbitrary
   * repository commits even before the backend's IsKnownJobCommit
   * gate refuses unrelated SHAs.
   */
  selectChainCommit(sha: string): void {
    const info = this.currentJob;
    if (!info) return;
    const entry = this.commitChain().find((c) => c.sha === sha);
    if (!entry) return;
    if (this.selectedCommitSha() === sha) return;
    this.selectedCommitSha.set(sha);
    this.loadChainCommit(entry);
  }

  /** Retry the current selection without changing its SHA or aggregate mode. */
  retryCommitFiles(): void {
    if (this.commitFilesState() !== 'error' || this.viewMode() !== 'commit') return;
    const sha = this.selectedCommitSha();
    if (sha === null) this.loadAggregate();
    else {
      const entry = this.commitChain().find(commit => commit.sha === sha);
      if (entry) this.loadChainCommit(entry);
    }
  }

  private loadChainCommit(entry: TaskCommitInfo): void {
    const context = this.readContext({ kind: 'commit', sha: entry.sha });
    if (!context) return;
    this.loadCommitFiles(context, entry,
      this.jobService.getJobCommitFilesBySha(context.taskId, entry.sha, context.watchPath));
  }

  /**
   * Load the recorded-commit snapshot for the current job. Tasks that have
   * been auto-committed on progress→review carry a TaskCommitInfo on
   * job.json — the backend re-derives the file list from `git show` so the
   * pane stays accurate even after history rewrites.
   */
  loadCommitDetail(): void {
    const entry = this.commitChain().find(commit => commit.sha === this.selectedCommitSha());
    if (!entry) return;
    const context = this.readContext({ kind: 'commit', sha: entry.sha });
    if (!context) return;
    const recordedSha = this.currentJob?.commit?.sha;
    if (recordedSha && recordedSha !== entry.sha) {
      this.loadChainCommit(entry);
      return;
    }
    this.loadCommitFiles(context, entry, this.jobService.getJobCommit(context.taskId, context.watchPath));
  }

  private resetCommitFiles(): void {
    this.selectedCommitSha.set(null);
    this.commitDetail.set(null);
    this.aggregateFiles.set([]);
    this.clearFileSelection();
    this.commitFilesState.set('idle');
  }

  private loadCommitFiles(
    context: GitReadContext,
    entry: TaskCommitInfo | null,
    source: Observable<{ files: GitFileChange[]; sha?: string; commit?: TaskCommitInfo | null }>,
  ): void {
    // Keep the known chain header while the files load, including on retry.
    this.commitDetail.set(entry ? { commit: entry, files: [] } : null);
    this.aggregateFiles.set([]);
    this.clearFileSelection();
    this.commitFilesState.set('loading');
    this.read('commitFiles', context, source, {
      next: response => {
        const replySha = response?.sha ?? response?.commit?.sha;
        const wrongCommit = entry && replySha && replySha !== entry.sha;
        this.settleCommitFiles(
          isGitFactsWarming(response) || wrongCommit ? undefined : response?.files,
          entry && response?.commit?.sha === entry.sha ? response.commit : entry,
        );
      },
      error: () => this.commitFilesState.set('error'),
    });
  }

  private settleCommitFiles(files: GitFileChange[] | undefined, entry: TaskCommitInfo | null): void {
    // A warming or missing payload has not confirmed an empty change set.
    if (!Array.isArray(files)) {
      this.commitFilesState.set('error');
      return;
    }
    if (entry) this.commitDetail.set({ commit: entry, files });
    else this.aggregateFiles.set(files);
    this.commitFilesState.set('loaded');
    const first = files[0]?.path;
    if (first) this.selectDiffPath(first);
  }

  refresh(): void {
    const context = this.readContext({ kind: 'worktree' });
    if (!context) return;
    this.loading.set(true);
    // Worktree diff slice can shift between refreshes (file edited again,
    // staged, etc.); drop any cached worktree entries so the next click
    // picks up a fresh diff. Commit-mode entries are immutable per sha,
    // so we keep those.
    this.invalidateWorktreeCaches();
    // An open file can finish loading during polling. A read begun before this
    // refresh cannot restore the worktree cache for the next selection.
    this.worktreeRefreshGeneration = this.readGeneration;
    this.read('status', context, this.jobService.getGitStatus(context.taskId, context.watchPath), {
      next: (status) => {
        this.status.set(status);
        this.loading.set(false);
        // If a previously selected file is no longer in the change set,
        // clear the diff so we don't keep stale text on screen.
        const selected = this.selectedDiffPath();
        if (this.viewMode() === 'worktree' && selected && !status.files.some((f) => f.path === selected)) {
          this.clearFileSelection();
        }
      },
      error: (err) => {
        this.loading.set(false);
        this.errorDialog.show(err, { title: 'Git status failed', source: `Task ${context.taskId}` });
      },
    });
  }

  selectDiffPath(path: string): void {
    if (!this.currentJob) return;
    const toggleOff = this.selectedDiffPath() === path;
    this.clearFileSelection();
    if (toggleOff) return;
    this.selectedDiffPath.set(path);
    this.loadDiff(path);
  }

  private clearFileSelection(): void {
    this.cancelReads('diff', 'preview');
    this.selectedDiffPath.set(null);
    this.diffText.set('');
    this.resetPreview();
  }

  private loadDiff(path: string): void {
    const ref = this.selectedRef();
    const context = this.readContext(ref, path);
    if (!context) return;
    const { taskId, watchPath } = context;
    const cacheKey = gitContextKey(context);
    const cached = this.cacheGet(cacheKey);
    if (cached !== undefined) {
      this.diffText.set(cached);
      return;
    }
    const source: Observable<string | { diff: string }> = ref.kind === 'worktree'
      ? this.jobService.getGitDiff(taskId, path, watchPath)
      : ref.kind === 'commit'
        ? this.jobService.getJobCommitDiffBySha(taskId, ref.sha, path, watchPath)
        : this.jobService.getJobCommitDiffAggregate(taskId, path, watchPath);
    this.read('diff', context, source, {
      next: (res, identity) => {
        if (isGitFactsWarming(res)) {
          this.diffText.set(DIFF_WARMING_TEXT);
          return;
        }
        const text = typeof res === 'string' ? res : typeof res?.diff === 'string' ? res.diff : '';
        if (text && this.canCache(identity)) this.cachePut(cacheKey, text);
        this.diffText.set(text);
      },
      error: () => this.diffText.set('(failed to load diff)'),
    });
  }

  /**
   * Fetch the formatted-preview source for a path (md/html rendering). Serves
   * from an LRU cache when possible so toggling Diff <-> Preview is instant;
   * otherwise pulls the file text from the ref that backs the current view
   * (working tree, the selected commit, or the newest task commit for the
   * aggregated diff). Late responses are dropped when the selection has moved
   * on, mirroring {@link selectDiffPath}'s stale-guard.
   */
  loadPreview(path: string): void {
    if (!path || this.selectedDiffPath() !== path || this.reads.has('preview')) return;
    const ref = this.selectedRef();
    const context = this.readContext(ref, path);
    if (!context) return;
    const { taskId, watchPath } = context;

    const key = gitContextKey(context);
    const cached = this.previewCacheGet(key);
    if (cached) {
      this.previewContent.set(cached.isBinary ? '' : cached.content);
      this.previewIsBinary.set(cached.isBinary);
      this.previewError.set(null);
      this.previewLoading.set(false);
      return;
    }

    this.previewContent.set(null);
    this.previewIsBinary.set(false);
    this.previewError.set(null);
    this.previewLoading.set(true);

    const sha = ref.kind === 'commit' ? ref.sha : ref.kind === 'aggregate' ? ref.previewSha : null;
    if (ref.kind !== 'worktree' && !sha) {
      this.previewLoading.set(false);
      this.previewError.set('No commit to preview.');
      return;
    }
    const source = sha
      ? this.jobService.getJobCommitFileBySha(taskId, sha, path, watchPath)
      : this.jobService.getGitFileContent(taskId, path, watchPath);
    const fail = () => {
      this.previewLoading.set(false);
      this.previewError.set('Failed to load preview.');
    };
    this.read('preview', context, source, {
      next: (res, identity) => {
        if (isGitFactsWarming(res)) {
          fail();
          return;
        }
        const content = typeof res?.content === 'string' ? res.content : '';
        const isBinary = res?.isBinary === true;
        if (this.canCache(identity)) this.previewCachePut(key, { content, isBinary });
        this.previewLoading.set(false);
        this.previewIsBinary.set(isBinary);
        this.previewContent.set(isBinary ? '' : content);
      },
      error: fail,
    });
  }

  /** Newest SHA on the task's commit chain (the chain is oldest -> newest). */
  private newestCommitSha(): string | null {
    const active = this.activeCommitChain();
    const chain = active.length > 0 ? active : this.commitChain();
    return chain.length ? chain[chain.length - 1].sha : null;
  }

  private previewCacheGet(key: string): { content: string; isBinary: boolean } | undefined {
    const v = this.previewCache.get(key);
    if (v !== undefined) { this.previewCache.delete(key); this.previewCache.set(key, v); }
    return v;
  }
  private previewCachePut(key: string, value: { content: string; isBinary: boolean }): void {
    if (this.previewCache.has(key)) this.previewCache.delete(key);
    this.previewCache.set(key, value);
    while (this.previewCache.size > this.PREVIEW_CACHE_LIMIT) {
      const oldest = this.previewCache.keys().next().value;
      if (oldest === undefined) break;
      this.previewCache.delete(oldest);
    }
  }
  private resetPreview(): void {
    this.previewContent.set(null);
    this.previewIsBinary.set(false);
    this.previewError.set(null);
    this.previewLoading.set(false);
  }

  generateCommitMessage(): void {
    const info = this.currentJob;
    if (!info) return;
    this.generatingMsg.set(true);
    this.jobService.generateCommitMessage(info.id, info.watchPath).subscribe({
      next: (res) => {
        this.generatingMsg.set(false);
        if (res?.message) this.commitMessage.set(res.message);
      },
      error: (err) => {
        this.generatingMsg.set(false);
        this.errorDialog.show(err, {
          title: 'Generate commit message failed',
          source: `Task ${info.id}`,
        });
      },
    });
  }

  commit(): void {
    const info = this.currentJob;
    const msg = this.commitMessage().trim();
    if (!info || !msg) return;
    this.committing.set(true);
    this.jobService.commitJob(info.id, msg, info.watchPath).subscribe({
      next: () => {
        this.committing.set(false);
        this.commitMessage.set('');
        this.refresh();
      },
      error: (err) => {
        this.committing.set(false);
        this.errorDialog.show(err, { title: 'Commit failed', source: `Task ${info.id}` });
      },
    });
  }

  openInVsCode(): void {
    const info = this.currentJob;
    if (!info) return;
    this.jobService.openInVsCode(info.id, info.watchPath).subscribe({
      error: (err) =>
        this.errorDialog.show(err, { title: 'Open in VS Code failed', source: `Task ${info.id}` }),
    });
  }
}

function sameJobIdentity(a: TaskInfo | null, b: TaskInfo | null): boolean {
  return !!a && !!b && a.id === b.id && a.taskKey === b.taskKey && a.watchPath === b.watchPath;
}

function gitContextKey({ taskId, taskKey, watchPath, ref, path }: GitReadContext): string {
  return `${ref.kind}|${JSON.stringify([watchPath, taskKey, taskId, ref, path])}`;
}

function commitChainSignature(chain: TaskCommitInfo[]): string {
  return chain
    .map((commit) => `${commit.sha}:${commit.supersededBySha?.trim() ?? ''}:${commit.supersededByAttempt?.trim() ?? ''}`)
    .join('|');
}

function isSuperseded(commit: TaskCommitInfo): boolean {
  return !!commit.supersededBySha?.trim() || !!commit.supersededByAttempt?.trim();
}

/**
 * Match a code-review entry's reviewed-commit field against a commit SHA.
 * The review may record either a full or an abbreviated SHA (it stores
 * whatever HEAD resolved to at review time), so we accept a prefix match in
 * either direction rather than requiring equal-length strings.
 */
function reviewMatchesSha(reviewCommit: string | null | undefined, sha: string): boolean {
  if (!reviewCommit || !sha) return false;
  return sha === reviewCommit || sha.startsWith(reviewCommit) || reviewCommit.startsWith(sha);
}

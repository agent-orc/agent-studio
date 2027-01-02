import { DestroyRef, Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { EMPTY, Observable, Subscription, expand, retry, switchMap, timeout, timer } from 'rxjs';
import { TaskDetail, TaskInfo, TaskState } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { TaskDetailPrefetchService, type TaskCoreTarget } from './task-detail-prefetch.service';
import { LanePagerService, type LanePagerEntry, type LanePagerSnapshot } from './lane-pager.service';
import { BoardFiltersService } from '../../board/state/board-filters.service';
import { laneLabelFor } from './triage-actions.model';
import { perfMark, perfMeasure } from '../../../utils/perf-tracker';
import {
  clearTaskUrl,
  taskReferenceFromUrl,
  taskUrlKey,
  writeTaskUrl,
  type TaskUrlHistoryMode,
} from './task-url';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskSectionAccessService } from '../../../services/task-section-access.service';
import { parseStudioRoute } from '../../../core/navigation/studio-route';
import { subTabsOfPane } from '../../../core/navigation/task-detail-pane';
import { taskCoreKey, type TaskCore, type TaskCoreResult, type TaskDocumentData, type TaskResource,
  type ResourceName, type TaskUsageData, type TaskReviewData, type TaskHistoryData,
  type TaskGitData, type TaskOverviewData } from '../../../models/task-core.model';
import { emptyDetail, idleResources, nextResourceState, type ResourcePhase, type ResourceStates } from './task-resource-states';

export interface TaskDetailLoadError {
  taskLabel: string;
  message: string;
}

const TASK_PAGER_HISTORY_STATE = 'studioTaskPager';

/** A refused core read: the card is gone or this session may not open it. */
const CARD_NOT_AVAILABLE_MESSAGE = 'This card is not available to this account.';

interface CoreOpenOptions {
  /** Reuse the current task tab once the core is accepted. */
  replaceTab?: boolean;
  /** Runs once, when the first core of this open is painted. */
  onAccepted?: (core: TaskCore) => void;
  /** Takes over a 404 when the project was inferred rather than known. */
  onNotFound?: () => void;
}

function httpStatus(error: unknown): number {
  return typeof error === 'object' && error !== null && 'status' in error
    ? Number((error as { status: unknown }).status) : 0;
}

/** A core read the server refused, as the HTTP status the selection handles; null otherwise. */
function coreRejection(result: TaskCoreResult): { status: number } | null {
  if (result.state === 'missing') return { status: 404 };
  if (result.state === 'denied') return { status: 403 };
  return null;
}

const REVIEW_FACT_LANES: ReadonlySet<string> = new Set<string>([
  TaskState.AutoReview, TaskState.HumanReview, TaskState.Escalated, TaskState.Completed,
]);

/** Whether the detail renders review facts before any tab opens. */
function reviewFactsShownUpfront(info: TaskInfo, core: TaskCore): boolean {
  return REVIEW_FACT_LANES.has(info.state) || !!core.blocking.needsInput;
}

/** The 202 body of a resource read while the task index re-hydrates. */
function indexWarming(reply: { reason: string | null }): boolean {
  return reply.reason === 'task-index-warming';
}

/** Public references resolve case-insensitively on the server (`AGT-12` = `agt-12`). */
function sameReference(a: string | null | undefined, b: string | null | undefined): boolean {
  return !!a && !!b && a.toLowerCase() === b.toLowerCase();
}

/** Run `work` after the browser had one frame to paint the current state. */
function afterNextPaint(work: () => void): void {
  if (typeof requestAnimationFrame === 'function') requestAnimationFrame(() => setTimeout(work, 0));
  else setTimeout(work, 0);
}

interface TaskBrowserHistoryState {
  [TASK_PAGER_HISTORY_STATE]?: LanePagerSnapshot | null;
}

/**
 * Cycle 9j job-detail-feature service: owns the "currently selected
 * job" state across the shell. Lifted out of `app.ts` per ADR-0034.
 *
 * Responsibilities:
 *   - `selected`        which TaskDetail (if any) the side panel renders
 *   - `triageToast`     transient banner shown by the triage panel
 *   - `triageLanePeers` siblings in the same lane (drives j/k navigation)
 *   - URL sync          `#/tasks/<AGT-NNN>` reproduces the open detail without
 *                       leaking a filesystem path
 *   - request token     drops late getDetail replies so panel doesn't
 *                       flash back open after Esc/lane-cleared close
 *
 * The triage HANDLERS (onTriageMove/Delete/Start, advanceToNextInLane)
 * stay in the shell because they orchestrate TaskService mutations,
 * ErrorDialogService, and the TaskDetailComponent ViewChild
 * (`clearTriageActing`). This service is just the selection state +
 * navigation primitives those handlers call.
 */
@Injectable({ providedIn: 'root' })
export class TaskSelectionService {
  private readonly jobService = inject(TaskService);
  private readonly notifications = inject(NotificationService);
  private readonly pager = inject(LanePagerService);
  private readonly prefetch = inject(TaskDetailPrefetchService);
  private readonly boardFilters = inject(BoardFiltersService);
  private readonly projectLookup = inject(ProjectLookupService);
  private readonly sectionAccess = inject(TaskSectionAccessService);
  private readonly destroyRef = inject(DestroyRef);

  /** How many slots ahead of the current pager index to warm. */
  private static readonly PREFETCH_LOOKAHEAD = 2;
  private static readonly DETAIL_TIMEOUT_MS = 15_000;
  private static readonly WARMING_RETRY_MS = 600;
  /** A pending review projection is re-read with a growing delay, a bounded number of times. */
  private static readonly REVIEW_PENDING_RETRY_MS = 1_500;
  private static readonly REVIEW_PENDING_RETRIES = 8;
  /** Longest wait for the project registry before a public URL is resolved server-side. */
  private static readonly REGISTRY_WAIT_MS = 3_000;

  constructor() {
    if (typeof window !== 'undefined') {
      const onPopState = () => this.restoreFromUrl(true);
      window.addEventListener('popstate', onPopState);
      this.destroyRef.onDestroy(() => window.removeEventListener('popstate', onPopState));
    }
    this.destroyRef.onDestroy(() => {
      this.openDetailToken++;
      this.cancelRequests();
    });

    // Ensure the lane-pager snapshot covers the currently selected job.
    // `openDetail` captures synchronously on the board-click path, so this
    // effect is a no-op there. The deep-link / URL-restore path sets
    // `selected` without capturing (no preceding click, and grouped() may
    // still be loading) - the effect re-runs once grouped() lands and
    // captures from the live lane peers so the pager appears without
    // requiring the user to press an arrow key first.
    //
    // `lastEnsuredJobKey` guards against re-capture after a mutation that
    // removes the open job from the snapshot (delete from menu, lane
    // dropdown move): `removeAndAdvance` shrinks the iteration BEFORE
    // `selected` is reset to the next job, so for one effect tick `snap`
    // no longer contains `selected.taskKey`. Without the guard the effect
    // would re-capture from the live (still-stale) grouped lane and
    // clobber the carefully-preserved iteration ordering.
    effect(() => {
      const sel = this.selected();
      if (!sel) {
        this.lastEnsuredJobKey = null;
        return;
      }
      const taskKey = sel.info.taskKey;
      const snap = this.pager.snapshot();
      if (snap && snap.jobs.some(j => j.taskKey === taskKey)) {
        // Existing iteration covers the open job; just keep the index
        // aligned (no-op when already aligned).
        this.pager.reanchorTo(taskKey);
        this.lastEnsuredJobKey = taskKey;
        return;
      }
      if (this.lastEnsuredJobKey === taskKey) return;
      const peers = this.peersForLane(sel.info.state);
      if (peers.length === 0) return;
      this.pager.capture(sel.info.state, peers, taskKey);
      this.lastEnsuredJobKey = taskKey;
    });

    // Warm next-peer cores after the current detail's first response window.
    // A pager change cancels lookahead for peers that are no longer next.
    let prefetchTimer: ReturnType<typeof setTimeout> | null = null;
    this.destroyRef.onDestroy(() => { if (prefetchTimer) clearTimeout(prefetchTimer); });
    effect(() => {
      const snap = this.pager.snapshot();
      if (prefetchTimer) clearTimeout(prefetchTimer);
      untracked(() => {
        const targets: TaskCoreTarget[] = [];
        for (let offset = 1; snap && offset <= TaskSelectionService.PREFETCH_LOOKAHEAD; offset++) {
          const entry = snap.jobs[snap.index + offset];
          if (!entry) break;
          const live = this.jobService.jobs().find(task => task.taskKey === entry.taskKey);
          const project = live ? this.projectFor(live) : this.projectHandleForStorageReference(entry.watchPath);
          if (project) targets.push({ project, id: entry.id, taskKey: entry.taskKey });
        }
        if (targets.length === 0) this.prefetch.prefetchCores([]);
        else prefetchTimer = setTimeout(() => this.prefetch.prefetchCores(targets), 1600);
      });
    });

    // Project access (AGT-2956): the registry lists only projects this viewer
    // may see. A project leaving it evicts its cores, so no core of a revoked
    // project can be painted from memory. An unloaded registry lists nothing
    // yet and revokes nothing.
    effect(() => {
      if (!this.projectLookup.loaded()) return;
      const projects = this.projectLookup.allProjects();
      const ids = new Set(projects.map(project => project.id));
      const names = new Set(projects.map(project => project.displayName));
      untracked(() => this.prefetch.retainCoreProjects((id, name) => id ? ids.has(id) : names.has(name)));
    });

    // A board-store event (push, own mutation, reconnect) marked the painted
    // core stale or evicted it: revalidate it conditionally. A 304 keeps the
    // view; a new generation reloads its resources; 403 and 404 revoke.
    const invalidated = this.prefetch.coreInvalidated.subscribe(key => {
      const core = this.selectedCore();
      const read = this.coreRead;
      if (core && read && (key === null || key === taskCoreKey(read.project, read.id)))
        this.refreshCore(this.openDetailToken, core, false);
    });
    this.destroyRef.onDestroy(() => invalidated.unsubscribe());

    // A public URL opened before the project registry arrived resumes on
    // the core path as soon as it lands (see `awaitRegistry`).
    effect(() => {
      if (!this.projectLookup.loaded()) return;
      untracked(() => {
        const wait = this.registryWait;
        if (!wait) return;
        clearTimeout(wait.timer);
        this.registryWait = null;
        if (wait.token === this.openDetailToken) wait.resume();
      });
    });
  }

  private lastEnsuredJobKey: string | null = null;
  private pendingTaskTabReplacement: string | null = null;
  private browserHistoryTaskKey: string | null = null;
  private registryWait: { token: number; resume: () => void; timer: ReturnType<typeof setTimeout> } | null = null;

  /**
   * Set to `true` when the user starts a triage decision (accept etc.)
   * and consumed by the next selection update so we mark the
   * `accept-to-next-rendered` performance interval exactly once per
   * click. The mark/measure is best-effort: any environment without
   * `performance.mark` (older browsers, SSR) silently no-ops.
   */
  private awaitingNextTaskRender = false;

  /**
   * Stamp the start of the accept -> next-task render measurement.
   * Called by the triage controller right before it tears down the
   * outgoing job so the marker brackets exactly the latency the user
   * feels. Names are stable strings the Playwright budget spec asserts
   * on.
   */
  markAcceptClick(): void {
    this.awaitingNextTaskRender = true;
    try {
      performance.mark('accept-click');
    } catch { /* mark API missing or out of buffer space */ }
  }

  /** Internal: pair the `accept-click` mark with `next-task-rendered`. */
  private markNextTaskRendered(): void {
    if (!this.awaitingNextTaskRender) return;
    this.awaitingNextTaskRender = false;
    try {
      performance.mark('next-task-rendered');
      performance.measure('accept-to-next-task', 'accept-click', 'next-task-rendered');
    } catch { /* the click mark may have been GC'd; not fatal */ }
  }

  readonly selected = signal<TaskDetail | null>(null);
  /** Cheap board snapshot used to paint the task route before detail I/O. */
  readonly detailPreview = signal<TaskInfo | null>(null);
  readonly selectedCore = signal<TaskCore | null>(null);
  readonly resourceStates = signal<ResourceStates>(idleResources());
  private activeRequests: Subscription[] = [];
  /** The running core revalidation; `afterConflict` re-reads conflicted sections on an unchanged generation. */
  private coreRefresh: { afterConflict: boolean } | null = null;
  /** Cache address of the selected core: `taskCoreKey(project, id)` plus the board key. */
  private coreRead: { project: string; id: string; taskKey: string } | null = null;
  /** Same-generation resource reloads after a conflict; bounded so a persistent mismatch cannot loop. */
  private conflictReloads = 0;
  private reviewPendingRetries = 0;
  /** The in-flight review read, so an evidence request can supersede a plain one. */
  private reviewRequest: { subscription: Subscription; evidence: boolean } | null = null;
  private reviewWithEvidence = false;
  /** The current document batch; a replacement batch supersedes and cancels the previous one. */
  private documentBatch = 0;
  private documentRequests: Subscription[] = [];
  private activeProject: string | null = null;
  private activeAttempt: string | null = null;
  /** The full detail read is the acceptance authority for the current core. */
  private acceptanceDetail: { taskKey: string; integration: TaskInfo['integration'] } | null = null;
  private acceptanceRequest?: Subscription;
  private pageEvidenceVisible = false;
  private expandedTab: string | null = null;

  /** Monotonic event consumed by the studio shell when Back returns to a non-task URL. */
  readonly browserRouteCleared = signal(0);
  /** The task whose detail was closed last (Back, Escape, delete, lane cleared); a new object per close. */
  readonly detailClosed = signal<{ taskKey: string | null } | null>(null);

  /**
   * True while a navigation fetch (pager step, board click, post-mutation
   * advance) is in flight WITHOUT a prefetched detail to paint instantly.
   * The detail header surfaces it as a small loading indicator so stepping
   * to a not-yet-warmed task gives feedback that the reload is happening.
   * Stays false on the cache-hit fast path — there is nothing to wait for.
   * Always toggled under the `openDetailToken` guard so a stale reply for a
   * superseded navigation never clears the spinner of the current one.
   */
  readonly detailLoading = signal(false);
  readonly detailLoadError = signal<TaskDetailLoadError | null>(null);
  private detailLoadRetry: (() => void) | null = null;

  /**
   * Transient banner shown by the triage panel auto-advance flow.
   * Kept as a signal so the existing template binding in the detail
   * pane (`@if (triageToast(); as toast) { … }`) keeps working; the
   * shared notification stack mirrors the same message so the user gets
   * it from either surface depending on what is on screen.
   */
  readonly triageToast = signal<string | null>(null);
  private triageToastTimer: ReturnType<typeof setTimeout> | null = null;
  private lastTriageNotificationId: number | null = null;

  /**
   * Anchors `triageLanePeers` to the lane the panel was opened in, so
   * walking peers and detecting external moves both key off this rather
   * than the live `selected().info.state` (which can change under us).
   */
  triageLaneState: string | null = null;

  /**
   * Monotonic token guarding the latest `openDetail` request. Bumped on
   * every open/close so a late HTTP reply for a stale job is dropped.
   * Without this the late reply re-sets `selected` and the panel pops
   * back open — visible as a "j to advance, Esc fails to close" race.
   */
  private openDetailToken = 0;

  /**
   * Peers in the same on-disk lane as the currently selected job. The
   * mapping is keyed by the filesystem state on `info.state`; virtual
   * sub-lanes (e.g. `2-ready-intake`) merge back into their parent
   * because they share the same disk lane.
   */
  readonly triageLanePeers = computed<TaskInfo[]>(() => {
    const sel = this.selected();
    if (!sel) return [];
    return this.peersForLane(sel.info.state);
  });

  /**
   * Peers in a specific on-disk lane. Used by `openDetail` to capture
   * the lane-pager snapshot at the moment of click, where `selected` is
   * still the previous detail (or null) and the lookup must key off the
   * incoming job's state, not the stale signal.
   *
   * Reads the project-scoped + faceted-filtered feed (`filteredGrouped`),
   * NOT the raw `jobService.grouped()`. This is the single source of truth
   * the lane-count badge already counts (`displayGrouped` → `filteredGrouped`),
   * so the detail pager's "N / M" total matches the lane badge under every
   * scope/filter combination. Reading the raw feed here was the bug: with a
   * project filter active the pager captured every project's lane peers (e.g.
   * 126) while the badge showed only the scoped subset (e.g. 116).
   */
  peersForLane(state: string): TaskInfo[] {
    const g = this.boardFilters.filteredGrouped();
    switch (state) {
      case TaskState.Backlog:          return g.backlog ?? [];
      case TaskState.Preparation:      return g.preparation ?? [];
      case TaskState.OrchestratorPrep: return g.orchestratorPrep ?? [];
      case TaskState.Ready:            return g.ready ?? [];
      case TaskState.Progress:         return g.progress ?? [];
      case TaskState.FailedPickup:     return g.failedPickup ?? [];
      case TaskState.AutoReview:       return g.autoReview ?? [];
      case TaskState.HumanReview:      return g.humanReview ?? [];
      case TaskState.Escalated:        return g.escalated ?? [];
      case TaskState.Completed:        return g.completed ?? [];
      case TaskState.Archive:          return g.archive ?? [];
      default:                       return [];
    }
  }

  isSelected(job: TaskInfo): boolean {
    return this.selected()?.info.taskKey === job.taskKey;
  }

  /** Keep every app-owned task link on the stable key-only URL contract. */
  syncTaskUrl(info: TaskInfo, mode: TaskUrlHistoryMode = 'replace'): boolean {
    const key = taskUrlKey(info);
    if (!key) return false;
    writeTaskUrl(key, mode, this.taskHistoryState());
    return true;
  }

  /** Consume the one-shot tab-reuse intent attached to an in-place task navigation. */
  consumeTaskTabReplacement(taskKey: string): boolean {
    if (this.pendingTaskTabReplacement !== taskKey) return false;
    this.pendingTaskTabReplacement = null;
    return true;
  }

  /**
   * Consume the one reconciliation pass granted to a browser-history restore.
   * The restored detail may now live outside the pager's anchored lane, but
   * that initial mismatch is navigation, not a fresh external lane change.
   * Later changes to the same task must flow through normal reconciliation.
   */
  consumeBrowserHistorySelection(taskKey: string, restoredState: string): boolean {
    if (this.browserHistoryTaskKey !== taskKey) return false;
    this.browserHistoryTaskKey = null;
    // The pager snapshot deliberately remains anchored to the review lane,
    // while external-change detection now compares against the task's lane at
    // the restored point in time. This prevents incidental effect reruns from
    // shrinking the restored pager, yet a later state change still diverges.
    this.triageLaneState = restoredState;
    return true;
  }

  /** Select a detail already fetched by another shell surface. */
  selectResolvedDetail(detail: TaskDetail, mode: TaskUrlHistoryMode = 'push'): void {
    this.browserHistoryTaskKey = null;
    this.syncTaskUrl(detail.info, mode);
    const token = ++this.openDetailToken;
    this.triageLaneState = detail.info.state;
    this.setSelectedFromAdvance(detail, token);
  }

  /** Restore the task and lane iteration after an optimistic lane move is refused. */
  restoreFailedMove(detail: TaskDetail, pagerSnapshot: LanePagerSnapshot | null): void {
    ++this.openDetailToken;
    this.cancelRequests();
    this.dismissTriageToast();
    if (pagerSnapshot) this.pager.restore(pagerSnapshot);
    else this.pager.clear();
    this.triageLaneState = detail.info.state;
    this.browserHistoryTaskKey = null;
    this.pendingTaskTabReplacement = detail.info.taskKey;
    this.syncTaskUrl(detail.info, 'replace');
    this.showFullDetail(detail);
  }

  private projectFor(info: TaskInfo): string {
    const project = this.projectLookup.getProjectDisplay(info.projectName, info.watchPath);
    return project.id ?? project.shortCode ?? project.displayName;
  }

  /** Abort every request of the current selection, including a registry wait. */
  private cancelRequests(): void {
    for (const request of this.activeRequests) request.unsubscribe();
    this.activeRequests = [];
    this.coreRefresh = null;
    if (this.registryWait) clearTimeout(this.registryWait.timer);
    this.registryWait = null;
  }

  /**
   * True while `core` is still the painted generation of the selection
   * that `token` opened. Every reply is checked against this before it may
   * touch selection state, so late replies for a superseded task, project,
   * attempt or core generation are dropped.
   */
  private isCurrent(token: number, core: TaskCore): boolean {
    const current = this.selectedCore();
    return token === this.openDetailToken && !!current && current.id === core.id
      && current.coreVersion === core.coreVersion
      && current.runtime.attemptId === core.runtime.attemptId;
  }

  /**
   * Only a refused core read lands here: the card itself is gone or no
   * longer readable for this session. Section reads go through
   * `sectionRefused`, which never clears the selection on its own.
   */
  private revokeSelection(error: unknown, id: string): boolean {
    const status = httpStatus(error);
    if (status !== 403 && status !== 404) return false;
    this.prefetch.invalidate(id);
    this.cancelRequests();
    this.selectedCore.set(null);
    this.detailPreview.set(null);
    this.selected.set(null);
    this.detailLoading.set(false);
    this.failDetailLoad(error, id, () => this.restoreFromUrl(), CARD_NOT_AVAILABLE_MESSAGE);
    return true;
  }

  /**
   * A 403 or 404 on one detail section answers for that section only
   * (AGT-3669): a Product session is refused run internals such as usage,
   * yet may read the card. The section is hidden or marked and one core
   * revalidation decides whether the card itself is still readable; only a
   * refused core read revokes the selection.
   */
  private sectionRefused(name: ResourceName, error: unknown, token: number, core: TaskCore): boolean {
    const status = httpStatus(error);
    if (status !== 403 && status !== 404) return false;
    if (status === 404) this.setResourceState(name, 'unavailable', 'section-not-found');
    // The prompt and status documents are the card itself: mark them, never hide them.
    else if (name === 'documents') this.setResourceState(name, 'unavailable', 'document-access-denied');
    else this.setResourceState(name, 'restricted', 'section-access-denied');
    this.refreshCore(token, core, false);
    return true;
  }

  private coreInfo(core: TaskCore, board: TaskInfo | null, preserveDetails = false): TaskInfo {
    const base = board ?? {
      id: core.id, taskKey: core.taskKey,
      projectName: core.projectName, title: core.title, state: core.lane,
      order: core.order, agent: '', createdAt: '', lastActivity: '',
      sessionName: null, useOwnSession: null, lastUsage: null, execution: null,
      commit: null, model: null, cliType: null,
    } as TaskInfo;
    return {
      ...base, id: core.id, taskKey: core.taskKey, key: core.key,
      watchPath: core.watchPath, folderPath: core.folderPath,
      title: core.title, summary: core.summary ?? null,
      shortVersion: core.shortVersion ?? null, shortVersionGenerated: core.shortVersionGenerated ?? false, goal: core.goal ?? null, projectName: core.projectName, state: core.lane,
      archiveState: core.archiveState, enteredLaneAt: core.enteredLaneAt,
      order: core.order, mode: core.mode as TaskInfo['mode'],
      kind: core.kind as TaskInfo['kind'], taskType: core.taskType as TaskInfo['taskType'], released: core.released,
      model: core.pins.model ?? null, modelExplicit: core.pins.modelExplicit, pinMode: core.pins.pinMode ?? 'preference',
      thinkingLevel: core.pins.thinkingLevel ?? null,
      thinkingLevelExplicit: core.pins.thinkingLevelExplicit,
      cliType: core.pins.cliType as TaskInfo['cliType'],
      contextMode: core.pins.contextMode ?? null,
      useOwnSession: core.pins.useOwnSession ?? null,
      allowWebAccess: core.pins.allowWebAccess,
      noBranchExpected: core.pins.noBranchExpected,
      // Detail-only facts come from enrichment reads, never from the clicked
      // card. Human Review integration comes from the fresh full-detail read.
      ...(preserveDetails ? {} : {
        designDecisions: null,
        ...(core.lane === TaskState.HumanReview ? { integration: null } : {}),
        decision: null, planningSpawn: null, conceptDossier: null,
        olderBriefDelivery: null, relatedWikiPages: [], creationSource: undefined,
        completionClaim: null, parkedBlocker: null, needsInput: null,
        reviewProjection: null, provenance: null, references: undefined, waitsOn: null,
        acceptanceAttemptGap: null, waitingReason: null, plainReason: null, transitiveWaiters: null, briefCheck: null, quick: null,
      }),
    };
  }

  /**
   * Core-first open: paint the bounded core (cached when the pager warmed
   * it), revalidate it against the server, and only then start enrichment.
   * `onNotFound` lets callers whose project was inferred rather than known
   * hand a 404 to server-side resolution instead of failing the open.
   */
  private startCore(info: TaskInfo, project: string, token: number, retry: () => void,
    opts: CoreOpenOptions = {}): void {
    this.cancelRequests();
    this.acceptanceDetail = null;
    this.selectedCore.set(null);
    this.selected.set(null);
    this.detailPreview.set(info);
    this.detailLoading.set(true);
    this.activeProject = project;
    this.activeAttempt = null;
    this.coreRead = { project, id: info.id, taskKey: info.taskKey };
    this.resourceStates.set(idleResources());
    this.reviewWithEvidence = false;
    const accept = (core: TaskCore): boolean => {
      if (token !== this.openDetailToken || core.state === 'warming') return false;
      if (!sameReference(core.id, info.id) && !sameReference(core.key, info.id)
        && !sameReference(core.key, info.key)) return false;
      if (info.taskKey && core.taskKey !== info.taskKey) return false;
      this.acceptCore(core, info, project, token, opts);
      return true;
    };
    // A visited or lookahead core paints at once, current or stale. The read
    // below answers from the shared cache when that core is current and
    // revalidates it with its ETag otherwise.
    const cached = this.prefetch.peekCore(project, info.id);
    if (cached) accept(cached);
    const fail = (error: unknown) => {
      if (token !== this.openDetailToken) return;
      if (opts.onNotFound && httpStatus(error) === 404) {
        this.prefetch.invalidate(info.id);
        opts.onNotFound();
        return;
      }
      if (this.revokeSelection(error, info.id)) return;
      // Keep a painted cached core for transient read errors only.
      if (this.selectedCore()) return;
      this.detailLoading.set(false);
      this.failDetailLoad(error, info.key || info.id, retry);
    };
    const fetchCore = () => {
      const request = this.prefetch.getCore(project, info.id, info.taskKey).pipe(
        timeout({ first: TaskSelectionService.DETAIL_TIMEOUT_MS }),
      ).subscribe({
        next: result => {
          if (token !== this.openDetailToken) return;
          const rejected = coreRejection(result);
          if (rejected) {
            fail(rejected);
            return;
          }
          const core = result.core;
          if (!core) {
            // A cached core may already own the rich view and local edits.
            // Retry only the read, without resetting the painted selection.
            if (!this.selectedCore()) this.detailLoading.set(true);
            setTimeout(() => {
              if (token === this.openDetailToken) fetchCore();
            }, TaskSelectionService.WARMING_RETRY_MS);
            return;
          }
          // The task changed while this read was in flight: paint the reply,
          // then revalidate once instead of trusting it as current.
          const revalidate = result.state === 'stale' && core.state === 'ready';
          if (cached && cached.coreVersion === core.coreVersion && cached.runtimeVersion === core.runtimeVersion) {
            if (revalidate && this.selectedCore() === cached) this.refreshCore(token, cached, false);
            return;
          }
          if (accept(core)) {
            if (revalidate) this.refreshCore(token, core, false);
            return;
          }
          if (this.selectedCore()) return;
          // The server answered for another task than the reference names.
          // Never leave the route loading without an outcome.
          if (opts.onNotFound) {
            this.prefetch.invalidate(info.id);
            opts.onNotFound();
            return;
          }
          this.detailLoading.set(false);
          this.failDetailLoad({ status: 404 }, info.key || info.id, retry);
        },
        error: fail,
      });
      // A long index warm-up can require many retries; retain only live reads.
      this.activeRequests = this.activeRequests.filter(active => !active.closed);
      this.activeRequests.push(request);
    };
    fetchCore();
  }

  private acceptCore(core: TaskCore, info: TaskInfo, project: string, token: number,
    opts: CoreOpenOptions = {}): void {
    const previous = this.selectedCore();
    const generationChanged = !previous || previous.coreVersion !== core.coreVersion
      || previous.runtime.attemptId !== core.runtime.attemptId;
    // A new generation invalidates every enrichment reply still in flight.
    if (previous && generationChanged) {
      this.cancelRequests();
      this.acceptanceDetail = null;
    }
    this.activeProject = core.projectId;
    this.activeAttempt = core.runtime.attemptId ?? null;
    this.selectedCore.set(core);
    this.detailLoading.set(false);
    this.clearDetailLoadFailure();
    const rich = this.selected();
    if (rich) this.selected.set({ ...rich, info: this.coreInfo(core, rich.info, !generationChanged) });
    else this.detailPreview.set(this.coreInfo(core, this.detailPreview() ?? info));
    if (!previous) {
      if (opts.replaceTab) this.pendingTaskTabReplacement = core.taskKey;
      opts.onAccepted?.(core);
      this.markNextTaskRendered();
      perfMark('job-select-rendered');
      perfMeasure('job-select-to-rendered', 'job-select-click', 'job-select-rendered');
    }
    // A board card and the Git resource carry cache-only integration. The
    // acceptance action needs the freshly computed fact from full task detail.
    if (core.lane === TaskState.HumanReview) this.loadAcceptanceDetail(core, project, token);
    if (!generationChanged) return;
    this.conflictReloads = 0;
    this.reviewPendingRetries = 0;
    this.resourceStates.set(idleResources());
    this.reviewWithEvidence = false;
    // Give the bounded core a paint opportunity before requesting documents.
    afterNextPaint(() => { if (this.isCurrent(token, core)) this.loadInitialDocuments(token); });
  }

  private loadAcceptanceDetail(core: TaskCore, project: string, token: number): void {
    this.acceptanceRequest?.unsubscribe();
    const read = () => this.withDetailTimeout(this.jobService.getFreshDetail(core.id, project));
    const request = read().pipe(
      // A team verdict can settle without changing the card's core generation.
      // Recheck only while this card is selected and still waiting.
      expand(detail => detail?.info?.taskKey === core.taskKey && detail.info.designDecisions?.some(item => item.blocksAcceptance)
        && this.isCurrent(token, core)
        ? timer(30_000).pipe(switchMap(() => read().pipe(retry({ delay: 30_000 })))) : EMPTY),
    ).subscribe({
      next: detail => {
        if (!detail?.info || !this.isCurrent(token, core)
          || detail.info.taskKey !== core.taskKey) return;
        this.acceptanceDetail = { taskKey: core.taskKey, integration: detail.info.integration };
        // AGT-3845: the acceptance read carries the review projection too, so
        // the grading-release notice next to Accept never waits on the
        // review resource.
        const review = detail.info.reviewProjection ? { reviewProjection: detail.info.reviewProjection } : {};
        const selected = this.selected();
        if (selected) {
          this.selected.set({ ...selected, info: { ...selected.info,
            integration: detail.info.integration, designDecisions: detail.info.designDecisions,
            commit: detail.info.commit, commits: detail.info.commits, ...review } });
        } else {
          const preview = this.detailPreview();
          if (preview) this.detailPreview.set({ ...preview,
            integration: detail.info.integration, designDecisions: detail.info.designDecisions,
            commit: detail.info.commit, commits: detail.info.commits, ...review });
        }
      },
      error: () => {
        // Keep acceptance held. A later core refresh retries the authority read.
      },
    });
    this.acceptanceRequest = request;
    this.activeRequests.push(request);
  }

  /** Re-read every section a generation conflict left stale, for the current core. */
  private reloadConflictedResources(token: number): void {
    const states = this.resourceStates();
    for (const name of Object.keys(states) as ResourceName[]) {
      if (states[name].phase !== 'stale' || states[name].reason !== 'core-generation-changed') continue;
      if (name === 'documents') this.loadInitialDocuments(token);
      else this.loadResource(name, name === 'review' && (this.pageEvidenceVisible || this.expandedTab === 'evidence'));
    }
  }

  /**
   * Revalidate the painted core: after a 409 (a resource answered for another
   * generation) and after a board-store event marked it stale. A new
   * generation reloads every resource through `acceptCore`; an unchanged one
   * re-reads only the sections a conflict left stale.
   */
  private refreshCore(token: number, core: TaskCore, afterConflict = true): void {
    if (!this.isCurrent(token, core)) return;
    if (this.coreRefresh) {
      this.coreRefresh.afterConflict ||= afterConflict;
      return;
    }
    const project = this.activeProject;
    const read = this.coreRead;
    const info = this.selected()?.info ?? this.detailPreview();
    if (!project || !read || !info) return;
    const refresh = { afterConflict };
    this.coreRefresh = refresh;
    const settle = () => { if (this.coreRefresh === refresh) this.coreRefresh = null; };
    const request = this.prefetch.revalidateCore(read.project, read.id, read.taskKey).pipe(
      timeout({ first: TaskSelectionService.DETAIL_TIMEOUT_MS }),
    ).subscribe({
      next: result => {
        settle();
        if (!this.isCurrent(token, core)) return;
        const rejected = coreRejection(result);
        if (rejected) {
          this.revokeSelection(rejected, core.id);
          return;
        }
        const fresh = result.core;
        if (!fresh) {
          setTimeout(() => this.refreshCore(token, core, refresh.afterConflict),
            TaskSelectionService.WARMING_RETRY_MS);
          return;
        }
        if (fresh.id !== core.id || fresh.taskKey !== core.taskKey
          || fresh.projectId !== project) return;
        const sameGeneration = fresh.coreVersion === core.coreVersion
          && fresh.runtime.attemptId === core.runtime.attemptId;
        this.acceptCore(fresh, info, project, token);
        // An unchanged generation resets nothing in acceptCore, so the
        // conflicted sections would stay stale. Re-read them once.
        if (refresh.afterConflict && sameGeneration && this.conflictReloads++ === 0)
          this.reloadConflictedResources(token);
      },
      error: error => {
        settle();
        if (this.isCurrent(token, core)) this.revokeSelection(error, core.id);
      },
    });
    this.activeRequests.push(request);
  }

  private resourceMatches<T>(reply: TaskResource<T>, core: TaskCore): boolean {
    return reply.id === core.id && reply.taskKey === core.taskKey
      && reply.projectId === this.activeProject
      && reply.coreVersion === core.coreVersion
      && reply.attemptId === this.activeAttempt;
  }

  private setResourceState(name: ResourceName, phase: ResourcePhase, reason: string | null): void {
    this.resourceStates.update(states => ({ ...states, [name]: nextResourceState(states[name], phase, reason) }));
  }

  private loadInitialDocuments(token: number): void {
    const core = this.selectedCore();
    const project = this.activeProject;
    if (!core || !project) return;
    // Conflict recovery and Retry can start a batch while an older one is
    // open; only the newest batch may paint or settle the section.
    for (const request of this.documentRequests) request.unsubscribe();
    this.documentRequests = [];
    const batch = ++this.documentBatch;
    const current = () => batch === this.documentBatch && this.isCurrent(token, core);
    this.setResourceState('documents', 'loading', null);
    const docs: Partial<Record<'prompt' | 'status', TaskDocumentData>> = {};
    let pending = 2;
    const finish = () => {
      if (--pending !== 0 || !current()) return;
      // The painted core stays; the rich view waits for the warm index.
      if (this.resourceStates().documents.phase === 'warming') {
        this.retryWhenWarm(token, core, 'documents', () => this.loadInitialDocuments(token));
        return;
      }
      if (this.resourceStates().documents.phase === 'stale'
        && this.resourceStates().documents.reason === 'core-generation-changed') return;
      const previous = this.selected();
      const info = this.detailPreview() ?? previous?.info;
      if (!info) return;
      const detail = previous ?? emptyDetail(info, core);
      this.selected.set({ ...detail,
        promptMarkdown: docs.prompt?.markdown ?? core.prompt.text ?? null,
        statusMarkdown: docs.status?.markdown ?? core.statusSummary.text ?? null,
        summaryState: docs.status?.summaryState ?? null,
        summaryAssessment: docs.status?.assessment ?? null });
      this.detailPreview.set(null);
      if (this.resourceStates().documents.phase === 'loading')
        this.setResourceState('documents', 'ready', null);
      // Overview and the selected tab's resource are requested only after the
      // rich view has a paint opportunity.
      afterNextPaint(() => {
        if (!current()) return;
        this.loadResource('overview');
        // Review facts feed the round-budget banner, the escalation summary
        // and the delivery-claim panel, which show without opening a tab on
        // cards in review, escalated, completed or waiting for input. Other
        // lanes load review only when its tab opens.
        if (this.pageEvidenceVisible) this.loadResource('review', true);
        else if (reviewFactsShownUpfront(info, core)) this.loadResource('review');
        // AGT-3704: the Human Review Accept reads its integration verdict from
        // the Git resource, and the Git pane is closed by default.
        if (core.lane === TaskState.HumanReview) this.loadResource('git');
        this.loadResourcesForTab(this.expandedTab);
      });
    };
    for (const name of ['prompt', 'status'] as const) {
      const request = this.jobService.getDetailResource<TaskDocumentData>(core.id, project,
        core.coreVersion, 'documents', name).pipe(
          timeout({ first: TaskSelectionService.DETAIL_TIMEOUT_MS }),
        ).subscribe({
        next: reply => {
          if (current()) {
            if (indexWarming(reply)) this.setResourceState('documents', 'warming', reply.reason);
            else if (!this.resourceMatches(reply, core)) {
              this.setResourceState('documents', 'stale', 'core-generation-changed');
              this.refreshCore(token, core);
            }
            else if (reply.state === 'ready') docs[name] = reply.data;
            else this.setResourceState('documents', reply.state === 'stale' ? 'stale' : 'unavailable', reply.reason);
          }
          finish();
        },
        error: error => {
          if (current() && !this.sectionRefused('documents', error, token, core)) {
            if (httpStatus(error) === 409) {
              this.setResourceState('documents', 'stale', 'core-generation-changed');
              this.refreshCore(token, core);
            } else this.setResourceState('documents', 'error', 'Document request failed');
          }
          finish();
        },
      });
      this.activeRequests.push(request);
      this.documentRequests.push(request);
    }
  }

  /**
   * Load one enrichment resource for the painted core. Callers own the
   * trigger: usage after the rich paint, Git when its pane is visible, and
   * history / review evidence on explicit expansion.
   */
  loadResource(name: Exclude<ResourceName, 'documents'>, evidence = false): void {
    const core = this.selectedCore();
    const project = this.activeProject;
    if (!core || !project) return;
    if (this.resourceStates()[name].phase === 'ready' &&
      (name !== 'review' || !evidence || this.reviewWithEvidence)) return;
    if (this.resourceStates()[name].phase === 'loading') {
      // Evidence is a superset of the plain review read: replace that read
      // instead of dropping the evidence request behind it.
      const review = this.reviewRequest;
      if (name !== 'review' || !evidence || !review || review.evidence || review.subscription.closed) return;
      review.subscription.unsubscribe();
    }
    if (this.resourceStates()[name].phase === 'restricted') return;
    if (!this.sectionAccess.canRead(name)) {
      this.setResourceState(name, 'restricted', 'section-access-denied');
      return;
    }
    const token = this.openDetailToken;
    this.setResourceState(name, 'loading', null);
    const request = this.jobService.getDetailResource<TaskUsageData | TaskReviewData | TaskHistoryData | TaskGitData | TaskOverviewData>(
      core.id, project, core.coreVersion, name, undefined, evidence).pipe(
        timeout({ first: TaskSelectionService.DETAIL_TIMEOUT_MS }),
      ).subscribe({
      next: reply => {
        if (!this.isCurrent(token, core)) return;
        if (indexWarming(reply)) {
          this.setResourceState(name, 'warming', reply.reason);
          this.retryWhenWarm(token, core, name, () => this.loadResource(name, evidence));
          return;
        }
        if (!this.resourceMatches(reply, core)) {
          this.setResourceState(name, 'stale', 'core-generation-changed');
          this.refreshCore(token, core);
          return;
        }
        this.setResourceState(name, reply.state === 'ready' ? 'ready' : reply.state,
          reply.reason);
        if (name === 'review' && reply.state === 'ready') this.reviewWithEvidence = evidence;
        const detail = this.selected();
        if (!detail) return;
        if (name === 'overview') {
          if (reply.state === 'ready')
            this.selected.set({ ...detail, info: { ...detail.info, ...reply.data as TaskOverviewData } });
          return;
        }
        if (name === 'review') {
          const data = reply.data as TaskReviewData;
          // AGT-3845: a pending read still carries the published projection
          // GET /api/tasks/{id} serves; keep it and re-read until ready.
          this.selected.set({ ...detail,
            info: data.reviewProjection
              ? { ...detail.info, reviewProjection: data.reviewProjection } : detail.info,
            reviewEvidence: data.evidence ?? detail.reviewEvidence });
          if (reply.state === 'ready') this.reviewPendingRetries = 0;
          else this.retryReviewWhilePending(token, core, evidence, reply.reason);
          return;
        }
        if (name === 'git') {
          const data = reply.data as TaskGitData;
          this.selected.set({ ...detail, info: reply.state === 'ready'
            ? { ...detail.info, ...data,
              integration: core.lane === TaskState.HumanReview
                ? this.acceptanceDetail?.integration ?? null : data.integration }
            : { ...detail.info, commit: data.commit, commits: data.commits } });
          return;
        }
        if (reply.state !== 'ready') return;
        if (name === 'usage') {
          const data = reply.data as TaskUsageData;
          this.selected.set({ ...detail, contextUsage: data.contextUsage,
            info: { ...detail.info,
              tokenSummary: data.tokenSummary ?? null,
              lastUsage: data.lastUsage ?? null } });
        }
        if (name === 'history') {
          const data = reply.data as TaskHistoryData;
          this.selected.set({ ...detail, promptHistory: data.promptHistory,
            titleHistory: data.titleHistory, log: data.log });
        }
      },
      error: error => {
        if (!this.isCurrent(token, core) || this.sectionRefused(name, error, token, core)) return;
        const stale = httpStatus(error) === 409;
        this.setResourceState(name, stale ? 'stale' : 'error',
          stale ? 'core-generation-changed' : `${name} request failed`);
        if (stale) this.refreshCore(token, core);
      },
    });
    this.activeRequests.push(request);
    if (name === 'review') this.reviewRequest = { subscription: request, evidence };
  }

  /**
   * A review projection that does not carry the card's newest grade report
   * yet answers `review-projection-pending` (AGT-3845). The indexer publishes
   * it shortly after the report lands, so re-read with a growing, bounded
   * delay instead of leaving the card without its grading notice.
   */
  private retryReviewWhilePending(token: number, core: TaskCore, evidence: boolean, reason: string | null): void {
    if (reason !== 'review-projection-pending'
      || this.reviewPendingRetries >= TaskSelectionService.REVIEW_PENDING_RETRIES) return;
    const attempt = ++this.reviewPendingRetries;
    setTimeout(() => {
      const phase = this.resourceStates().review.phase;
      if (this.isCurrent(token, core) && phase !== 'ready' && phase !== 'loading')
        this.loadResource('review', evidence);
    }, TaskSelectionService.REVIEW_PENDING_RETRY_MS * attempt);
  }

  /**
   * A task the index is re-hydrating answers 202 on its resource reads, as
   * on the core route. That is transient, not revoked access: retry while
   * the same core generation is still painted.
   */
  private retryWhenWarm(token: number, core: TaskCore, name: ResourceName, retry: () => void): void {
    setTimeout(() => {
      if (this.isCurrent(token, core) && this.resourceStates()[name].phase === 'warming') retry();
    }, TaskSelectionService.WARMING_RETRY_MS);
  }

  /** Tests and Team share the guarded evidence projection. */
  setPageEvidenceVisible(visible: boolean): void {
    this.pageEvidenceVisible = visible;
    if (visible && this.selected() && this.selectedCore()) this.loadResource('review', true);
  }

  /**
   * History and review evidence load only when their tab is expanded. The
   * expanded tab is remembered, so a task switch, a new core generation or a
   * restored route reloads it with the rich paint instead of leaving it idle.
   */
  loadResourcesForTab(tab: string | null): void {
    this.expandedTab = tab;
    // Before the rich paint the documents own the request budget; the rich
    // paint loads the expanded tab (see loadInitialDocuments).
    if (!this.selected() || !this.selectedCore()) return;
    if (tab === 'evidence') this.loadResource('review', true);
    if (tab === 'code-review') this.loadResource('review');
    if (tab === 'timeline') this.loadResource('history');
  }

  retryDocuments(): void {
    if (this.selectedCore()) this.loadInitialDocuments(this.openDetailToken);
  }

  retryResource(name: ResourceName): void {
    if (this.resourceStates()[name].reason === 'core-generation-changed') {
      const core = this.selectedCore();
      // An explicit retry may re-read once more after an unchanged refresh.
      this.conflictReloads = 0;
      if (core) this.refreshCore(this.openDetailToken, core);
    } else if (name === 'documents') this.retryDocuments();
    else this.loadResource(name, name === 'review' && (this.pageEvidenceVisible || this.expandedTab === 'evidence'));
  }

  /**
   * Paint a full detail resolved through the legacy route (server-side
   * reference resolution, triage fallbacks). No core is active afterwards,
   * so no enrichment request can attach itself to this selection.
   */
  private showFullDetail(detail: TaskDetail, reviewRetry = 0): void {
    this.selectedCore.set(null);
    this.resourceStates.set(idleResources());
    this.detailPreview.set(null);
    this.detailLoading.set(false);
    this.clearDetailLoadFailure();
    this.selected.set(detail);
    this.markNextTaskRendered();
    this.rereadWhileReviewEvidencePending(detail, reviewRetry);
  }

  /**
   * AGT-3845: a lane move paints the card's full detail at once, but the
   * settled review's grade report is written right after the move. While the
   * server says so, read the card again with a growing, bounded delay, so the
   * grading notice appears without a manual refresh.
   */
  private rereadWhileReviewEvidencePending(detail: TaskDetail, retry: number): void {
    if (!detail.info.reviewEvidencePending || retry >= TaskSelectionService.REVIEW_PENDING_RETRIES) return;
    const token = this.openDetailToken;
    const taskKey = detail.info.taskKey;
    setTimeout(() => {
      if (token !== this.openDetailToken || this.selectedCore() || this.selected()?.info.taskKey !== taskKey) return;
      const request = this.jobService.getDetail(detail.info.id, detail.info.watchPath).subscribe({
        next: fresh => {
          if (token !== this.openDetailToken || this.selectedCore()
            || this.selected()?.info.taskKey !== taskKey || fresh.info.taskKey !== taskKey) return;
          this.showFullDetail(fresh, retry + 1);
        },
        error: () => undefined,
      });
      this.activeRequests.push(request);
    }, TaskSelectionService.REVIEW_PENDING_RETRY_MS * (retry + 1));
  }

  /**
   * Server-side resolution for a pager entry whose project the registry
   * cannot place (registry not loaded, storage moved, foreign workspace).
   * The route key or id goes to the backend, which resolves the task.
   */
  private resolvePagerEntryOnServer(entry: LanePagerEntry, token: number, retry: () => void): void {
    this.cancelRequests();
    this.selectedCore.set(null);
    this.detailLoading.set(true);
    const request = this.withDetailTimeout(this.jobService.getDetail(entry.routeKey || entry.id)).subscribe({
      next: detail => {
        if (token !== this.openDetailToken) return;
        if (!entry.routeKey) this.syncTaskUrl(detail.info, 'push');
        // Re-anchor the triage lane to the snapshot's lane so the
        // external-advance effect in the shell doesn't fire on the
        // brand-new selection.
        this.triageLaneState = this.pager.snapshot()?.lane ?? detail.info.state;
        this.pendingTaskTabReplacement = detail.info.taskKey;
        this.showFullDetail(detail);
      },
      error: error => {
        if (token !== this.openDetailToken) return;
        this.detailLoading.set(false);
        this.failDetailLoad(error, entry.routeKey || entry.id, retry);
      },
    });
    this.activeRequests.push(request);
  }

  private withDetailTimeout(request: Observable<TaskDetail>): Observable<TaskDetail> {
    return request.pipe(timeout({ first: TaskSelectionService.DETAIL_TIMEOUT_MS }));
  }

  /**
   * Resolve a persisted composite key's storage reference to registry
   * identity. Older search snapshots may include the lane directory below
   * the project root, so use the longest containing registry path. The
   * storage reference is never sent to the detail endpoint.
   */
  private projectHandleForStorageReference(storageReference: string): string | undefined {
    const normalize = (value: string) =>
      value.replace(/[\\/]+/g, '/').replace(/\/+$/, '').toLowerCase();
    const reference = normalize(storageReference);
    const project = [...this.projectLookup.allProjects()]
      .filter(candidate => {
        const storage = normalize(candidate.storageLocation);
        return reference === storage || reference.startsWith(`${storage}/`);
      })
      .sort((left, right) => right.storageLocation.length - left.storageLocation.length)[0];
    return project?.id ?? project?.shortCode ?? project?.displayName;
  }

  private projectForPublicReference(reference: string): { id: string; storageLocation: string; displayName: string } | null {
    const dash = reference.lastIndexOf('-');
    const prefix = dash > 0 ? reference.slice(0, dash).toLowerCase() : null;
    const projects = [...this.projectLookup.allProjects()];
    return projects.find(project => project.shortCode?.toLowerCase() === prefix)
      ?? (projects.length === 1 ? projects[0] : null);
  }

  /**
   * Board and Explorer entry point. Publishes the cheap route shell now and
   * starts detail work only after the browser has had a frame to paint it.
   */
  openDetailAfterPaint(job: TaskInfo): void {
    const previewToken = ++this.openDetailToken;
    this.prepareDetailLoad(() => this.openDetailAfterPaint(job));
    this.detailPreview.set(job);
    this.detailLoading.set(true);
    const start = () => {
      if (previewToken !== this.openDetailToken) return;
      this.openDetail(job);
    };
    if (typeof requestAnimationFrame !== 'function') {
      start();
      return;
    }
    requestAnimationFrame(() => setTimeout(start, 0));
  }

  /**
   * Open the side panel for `job`. Updates URL + fetches detail. By
   * default captures a fresh lane-pager snapshot anchored on `job` —
   * pass `{ keepPagerSnapshot: true }` from the pager step itself so
   * the in-progress iteration is preserved rather than re-captured.
   */
  openDetail(job: TaskInfo, opts: { keepPagerSnapshot?: boolean } = {}): void {
    this.browserHistoryTaskKey = null;
    // Step 1 of the perf-baseline contract: job-select click span. The
    // accept-to-next-task pipeline owns its own marks via markAcceptClick;
    // this one covers ad-hoc board clicks where no accept-click preceded.
    perfMark('job-select-click');
    this.prepareDetailLoad(() => this.openDetail(job, opts));
    // Paint the task shell from the already-resident board record. The heavy
    // detail request and all child-section requests can now run after the
    // route is visible instead of holding the user on the board.
    this.detailPreview.set(job);
    this.triageLaneState = job.state;
    if (!opts.keepPagerSnapshot) {
      // Capture peers for `job.state` directly: at this point `selected`
      // may still be null or pointing at a prior detail in a different
      // lane, so the `triageLanePeers` computed (which keys off
      // `selected.info.state`) would yield the wrong list or an empty
      // list. `peersForLane` looks up the live grouped lane.
      this.pager.capture(job.state, this.peersForLane(job.state), job.taskKey);
    }
    this.syncTaskUrl(job, 'push');
    const token = ++this.openDetailToken;
    this.startCore(job, this.projectFor(job), token, () => this.openDetail(job, opts));
  }

  /**
   * Lane dropdown navigation (ASS-661): re-point the pager at `state` and
   * open a task in it. The dropdown is navigation-only — it never moves the
   * current task; it only chooses which lane Prev/Next pages through.
   *
   *   - Empty lane  → toast and stay put (the snapshot keeps its lane).
   *   - Current task already lives in `state` → anchor on it (no jump).
   *   - Otherwise   → open the lane's first task.
   *
   * `openDetail` captures a fresh snapshot for the landed task's lane
   * synchronously, so callers that read the pager-lane signal right after
   * this returns see the new lane (used to re-sync the native <select>).
   */
  navigateToLane(state: string): void {
    const peers = this.peersForLane(state);
    if (peers.length === 0) {
      // AGT-3704: an owner picking a lane here may expect a move. Say how to move.
      this.showTriageToast(`No tasks in ${laneLabelFor(state)}. This list pages through lanes; `
        + 'it does not move this task. Use the lane action or the ⋯ menu to move it.', 6000);
      return;
    }
    const sel = this.selected();
    const onCurrent = sel && peers.find(p => p.taskKey === sel.info.taskKey);
    this.openDetail(onCurrent ?? peers[0]);
  }

  /**
   * Pager Prev / Next: step the snapshot's index and fetch the detail
   * at the new position. The snapshot is preserved (we don't re-capture
   * from the current live lane), so a status change on the previously
   * visible job does not break the iteration order. Returns true when
   * a step actually happened.
   */
  pagerStep(direction: -1 | 1): boolean {
    this.persistCurrentPagerInHistory();
    const entry = this.pager.step(direction);
    if (!entry) return false;
    this.loadPagerEntry(entry);
    return true;
  }

  /** Use the captured order, even after a live lane refresh. */
  readonly pagerJobs = computed(() => this.pager.snapshot()?.jobs ?? []);

  goToPeer(index: number): void {
    const snapshot = this.pager.snapshot();
    if (!snapshot || !snapshot.jobs[index] || index === snapshot.index) return;
    this.persistCurrentPagerInHistory();
    this.pager.restore({ ...snapshot, index });
    this.loadPagerEntry(snapshot.jobs[index]);
  }

  private loadPagerEntry(entry: LanePagerEntry): void {
    this.browserHistoryTaskKey = null;
    this.prepareDetailLoad(() => this.loadPagerEntry(entry));
    if (entry.routeKey) writeTaskUrl(entry.routeKey, 'push', this.taskHistoryState());
    this.openPagerEntry(entry, ++this.openDetailToken, () => this.loadPagerEntry(entry));
  }

  /**
   * Shared by pager steps and post-mutation advances. A registry-placed
   * entry opens core-first; anything else keeps the server-side resolution
   * by route key or id instead of failing the step.
   */
  private openPagerEntry(entry: LanePagerEntry, token: number, retry: () => void): void {
    const live = this.jobService.jobs().find(task => task.taskKey === entry.taskKey);
    const project = live ? this.projectFor(live) : this.projectHandleForStorageReference(entry.watchPath);
    if (!project) {
      this.resolvePagerEntryOnServer(entry, token, retry);
      return;
    }
    const info = live ?? { id: entry.id, key: entry.routeKey, taskKey: entry.taskKey,
      watchPath: entry.watchPath, projectName: project, state: this.pager.snapshot()?.lane ?? '',
      title: entry.title ?? entry.id } as TaskInfo;
    this.triageLaneState = this.pager.snapshot()?.lane ?? info.state;
    this.startCore(info, project, token, retry, { replaceTab: true });
  }

  closeDetail(): void {
    // Bump the token so any in-flight `openDetail` reply (e.g. user
    // pressed `j` then immediately Esc) drops its `selected.set` and
    // the panel does not pop back open after we close it.
    this.openDetailToken++;
    const closedTaskKey = this.selected()?.info.taskKey ?? this.detailPreview()?.taskKey ?? null;
    this.cancelRequests();
    this.selectedCore.set(null);
    this.detailLoading.set(false);
    this.clearDetailLoadFailure();
    this.detailPreview.set(null);
    this.selected.set(null);
    this.triageLaneState = null;
    this.browserHistoryTaskKey = null;
    this.pager.clear();
    clearTaskUrl('push');
    this.detailClosed.set({ taskKey: closedTaskKey });
  }

  /**
   * Studio-shell reload survival: hydrate `selected` from a persisted
   * task tab's `taskKey` (`<watchPath>::<id>`) without needing the board
   * to have loaded `jobs()` first. Used by the shell's active-tab→selection
   * sync effect so that on a cold reload the restored active task tab
   * paints its detail instead of the "No task selected" placeholder.
   *
   * On success the composite internal key is projected to the public
   * `#/tasks/<AGT-NNN>` route. The watch path never enters browser history.
   */
  openDetailByTaskKey(taskKey: string): void {
    if (this.browserHistoryTaskKey !== taskKey) this.browserHistoryTaskKey = null;
    const liveInfo = this.jobService.jobs().find(task => task.taskKey === taskKey);
    const sep = taskKey.lastIndexOf('::');
    if (!liveInfo && sep < 0) {
      this.detailLoading.set(false);
      this.failDetailLoad(null, taskKey, () => this.openDetailByTaskKey(taskKey));
      return;
    }
    const storageReference = taskKey.slice(0, sep);
    const jobId = taskKey.slice(sep + 2);
    if (!liveInfo && (!jobId || !storageReference)) {
      this.detailLoading.set(false);
      this.failDetailLoad(null, taskKey, () => this.openDetailByTaskKey(taskKey));
      return;
    }
    const label = liveInfo?.key || liveInfo?.id || jobId;
    const handle = liveInfo ? this.projectFor(liveInfo)
      : this.projectHandleForStorageReference(storageReference);
    if (handle) {
      this.prepareDetailLoad(() => this.openDetailByTaskKey(taskKey));
      const token = ++this.openDetailToken;
      const info = liveInfo ?? { id: jobId, taskKey: '', key: null,
        watchPath: storageReference, projectName: handle, state: '', title: jobId } as TaskInfo;
      this.startCore(info, handle, token, () => this.openDetailByTaskKey(taskKey), {
        onAccepted: core => { this.syncTaskUrl(this.coreInfo(core, info), 'replace'); this.triageLaneState = core.lane; },
      });
      return;
    }
    // The storage reference no longer maps to a registered project: let the
    // backend resolve the task id.
    this.prepareDetailLoad(() => this.openDetailByTaskKey(taskKey));
    this.cancelRequests();
    this.detailLoading.set(true);
    const token = ++this.openDetailToken;
    const request = this.withDetailTimeout(this.jobService.getDetail(jobId)).subscribe({
      next: (detail) => {
        if (token !== this.openDetailToken) return;
        this.syncTaskUrl(detail.info, 'replace');
        this.triageLaneState = detail.info.state;
        this.showFullDetail(detail);
      },
      error: (err) => {
        if (token !== this.openDetailToken) return;
        this.detailLoading.set(false);
        this.failDetailLoad(err, label, () => this.openDetailByTaskKey(taskKey));
      },
    });
    this.activeRequests.push(request);
  }

  /**
   * Studio-shell tab switch away from a task (board / project / hub / diff
   * / activity tab becomes active): drop the selection and strip stale task
   * route params so a subsequent F5 restores the *current* view rather than
   * re-opening the last task detail. Unlike `closeDetail`, this preserves
   * any hash-based overlay route in the URL.
   */
  clearSelectionForTabSwitch(): void {
    this.openDetailToken++;
    this.cancelRequests();
    this.selectedCore.set(null);
    this.detailLoading.set(false);
    this.clearDetailLoadFailure();
    this.detailPreview.set(null);
    this.selected.set(null);
    this.triageLaneState = null;
    this.browserHistoryTaskKey = null;
    this.pager.clear();
    this.clearTaskParamsFromUrl();
  }

  /** Strip task routing from the canonical hash or legacy query. */
  private clearTaskParamsFromUrl(): void {
    clearTaskUrl('replace');
  }

  /**
   * Reload and browser-history survival. `#/tasks/<key>` is canonical and is
   * resolved without a watch path. The legacy `?task=<key>` and
   * `?job=<slug>&watchPath=<path>` shapes remain readable, but a successful
   * lookup replaces them with the canonical key URL so the local path is not
   * retained in history.
   */
  restoreFromUrl(fromPopState = false): void {
    const currentUrl = new URL(window.location.href);
    const params = currentUrl.searchParams;
    const taskReference = taskReferenceFromUrl(currentUrl);
    const legacyJobId = params.get('job')?.trim() || null;
    const legacyWatchPath = params.get('watchPath')?.trim() || null;
    const legacy = !taskReference && !!legacyJobId;
    const canonicalWithLegacyResidue = !!taskReference && (!!legacyJobId || !!legacyWatchPath);

    if (fromPopState) {
      const restoredPager = this.pagerSnapshotFromHistory();
      if (restoredPager !== undefined) {
        if (restoredPager) this.pager.restore(restoredPager);
        else this.pager.clear();
      }
    }

    if (!taskReference && !legacyJobId) {
      if (this.registryWait) clearTimeout(this.registryWait.timer);
      this.registryWait = null;
      if (fromPopState) {
        this.openDetailToken++;
        this.cancelRequests();
        this.selectedCore.set(null);
        this.detailLoading.set(false);
        this.detailPreview.set(null);
        this.selected.set(null);
        this.triageLaneState = null;
        this.browserHistoryTaskKey = null;
        this.browserRouteCleared.update(value => value + 1);
      }
      this.pager.clear();
      return;
    }

    const route = parseStudioRoute(currentUrl.hash);
    this.expandedTab = route?.kind === 'task' ? route.subTab ?? subTabsOfPane(route.pane)[0] ?? null : null;
    const token = ++this.openDetailToken;
    this.prepareDetailLoad(() => this.restoreFromUrl(fromPopState));
    this.cancelRequests();
    this.detailLoading.set(true);
    const resolveOnServer = () => this.resolveUrlOnServer(token, fromPopState,
      taskReference, legacyJobId, legacyWatchPath, legacy || canonicalWithLegacyResidue);
    if (taskReference) {
      const project = this.projectForPublicReference(taskReference);
      if (project) {
        const info = { id: taskReference, taskKey: '', key: taskReference,
          watchPath: project.storageLocation, projectName: project.displayName,
          state: '', title: taskReference } as TaskInfo;
        this.startCore(info, project.id, token, () => this.restoreFromUrl(fromPopState), {
          replaceTab: fromPopState,
          onAccepted: core => {
            const resolved = this.coreInfo(core, info);
            if (canonicalWithLegacyResidue) this.syncTaskUrl(resolved, 'replace');
            this.browserHistoryTaskKey = fromPopState ? core.taskKey : null;
            this.anchorRestoredSelection(core.taskKey, core.lane);
          },
          // The project was inferred from the key prefix (or a sole project);
          // a miss there is not proof the task is gone.
          onNotFound: resolveOnServer,
        });
        return;
      }
      if (!this.projectLookup.loaded()) {
        this.awaitRegistry(token, () => this.restoreFromUrl(fromPopState), resolveOnServer);
        return;
      }
    }
    // Keyless tasks, foreign prefixes in multi-project workspaces, and the
    // legacy locators: the backend resolves the reference.
    resolveOnServer();
  }

  /**
   * Hold a cold public URL until the project registry lands, then retry on
   * the core path. A registry that never answers must not strand the
   * operator, so the wait is bounded and ends in server-side resolution.
   */
  private awaitRegistry(token: number, resume: () => void, fallback: () => void): void {
    const timer = setTimeout(() => {
      if (this.registryWait?.token !== token) return;
      this.registryWait = null;
      if (token === this.openDetailToken) fallback();
    }, TaskSelectionService.REGISTRY_WAIT_MS);
    this.registryWait = { token, resume, timer };
  }

  /** Keep a restored selection on the pager iteration it belongs to. */
  private anchorRestoredSelection(taskKey: string, lane: string): void {
    const snap = this.pager.snapshot();
    if (snap && snap.jobs.some(j => j.taskKey === taskKey)) {
      this.triageLaneState = snap.lane;
      this.pager.reanchorTo(taskKey);
    } else {
      if (snap) this.pager.clear();
      this.triageLaneState = lane;
    }
  }

  private resolveUrlOnServer(token: number, fromPopState: boolean, taskReference: string | null,
    legacyJobId: string | null, legacyWatchPath: string | null, rewriteUrl: boolean): void {
    this.cancelRequests();
    this.selectedCore.set(null);
    this.selected.set(null);
    this.detailPreview.set(null);
    this.detailLoading.set(true);
    const request = (taskReference
      ? this.withDetailTimeout(this.jobService.getDetail(taskReference))
      : this.withDetailTimeout(this.jobService.getDetail(legacyJobId!, legacyWatchPath ?? undefined))
    ).subscribe({
      next: (detail) => {
        if (token !== this.openDetailToken) return;
        // A clean canonical URL is deliberately left byte-for-byte untouched.
        // Legacy locators are redirected once, and mixed URLs are scrubbed
        // after the server proves which stable key owns the reference.
        if (rewriteUrl) this.syncTaskUrl(detail.info, 'replace');
        if (fromPopState) {
          this.pendingTaskTabReplacement = detail.info.taskKey;
          this.browserHistoryTaskKey = detail.info.taskKey;
        } else {
          this.browserHistoryTaskKey = null;
        }
        this.showFullDetail(detail);
        this.anchorRestoredSelection(detail.info.taskKey, detail.info.state);
      },
      error: (err) => {
        if (token !== this.openDetailToken) return;
        this.detailLoading.set(false);
        this.selected.set(null);
        this.detailPreview.set(null);
        this.triageLaneState = null;
        this.browserHistoryTaskKey = null;
        this.failDetailLoad(err, taskReference || legacyJobId || 'task', () => this.restoreFromUrl(fromPopState));
      },
    });
    this.activeRequests.push(request);
  }

  /**
   * Used by `advanceToNextInLane` in the shell to land on the next
   * peer without touching the URL via `openDetail` (which would
   * publish an intermediate state). Caller is responsible for the
   * URL update + token check; we just set the signal.
   */
  setSelectedFromAdvance(
    detail: TaskDetail,
    expectedToken: number,
    replaceCurrentTaskTab = false,
  ): void {
    if (expectedToken !== this.openDetailToken) return;
    this.cancelRequests();
    if (this.browserHistoryTaskKey !== detail.info.taskKey) this.browserHistoryTaskKey = null;
    if (replaceCurrentTaskTab) this.pendingTaskTabReplacement = detail.info.taskKey;
    this.showFullDetail(detail);
  }

  /**
   * After a user-initiated mutation removes the currently visible job
   * from the lane (delete from detail, lane change via state dropdown,
   * triage move/delete): drop the job from the pager snapshot and
   * navigate to the entry that now sits at its slot. When the lane is
   * empty (the job was the last in the iteration) close the panel and
   * surface a "Lane cleared." toast so the user knows the iteration
   * finished.
   *
   * Returns `true` when an advance happened (the panel now shows the
   * next job), `false` when the lane was cleared or there is no active
   * pager snapshot (e.g. the detail was opened from a deep-link with
   * no preceding board click); in the latter case the caller's default
   * post-mutation behaviour - usually `closeDetail()` - still applies.
   */
  advanceAfterMutation(departingJobKey: string, keepMovedCardWhenEmpty = false): boolean {
    const snapBefore = this.pager.snapshot();
    const wasInSnapshot = !!snapBefore && snapBefore.jobs.some(j => j.taskKey === departingJobKey);
    if (wasInSnapshot) this.persistCurrentPagerInHistory();
    const entry = this.pager.removeAndAdvance(departingJobKey);
    if (!entry) {
      if (wasInSnapshot) {
        if (keepMovedCardWhenEmpty) return false;
        // Snapshot existed and the departing job was in it: removeAndAdvance
        // cleared the iteration. Close the panel and toast so the user knows
        // they finished the lane.
        this.closeDetail();
        this.showTriageToast('Lane cleared.');
        return true;
      }
      return false;
    }
    this.triageLaneState = this.pager.snapshot()?.lane ?? this.triageLaneState;
    this.loadAdvancedEntry(entry);
    return true;
  }

  private loadAdvancedEntry(entry: LanePagerEntry): void {
    this.browserHistoryTaskKey = null;
    this.prepareDetailLoad(() => this.loadAdvancedEntry(entry));
    if (entry.routeKey) writeTaskUrl(entry.routeKey, 'push', this.taskHistoryState());
    this.openPagerEntry(entry, ++this.openDetailToken, () => this.loadAdvancedEntry(entry));
  }

  retryDetailLoad(): void {
    this.detailLoadRetry?.();
  }

  private prepareDetailLoad(retry: () => void): void {
    this.detailLoadRetry = retry;
    this.detailLoadError.set(null);
  }

  private taskHistoryState(): TaskBrowserHistoryState {
    if (typeof history === 'undefined') {
      return { [TASK_PAGER_HISTORY_STATE]: this.pager.snapshot() };
    }
    const current = history.state;
    const base = current && typeof current === 'object' ? current as Record<string, unknown> : {};
    return { ...base, [TASK_PAGER_HISTORY_STATE]: this.pager.snapshot() };
  }

  private persistCurrentPagerInHistory(): void {
    const current = this.selected();
    if (current) this.syncTaskUrl(current.info, 'replace');
  }

  private pagerSnapshotFromHistory(): LanePagerSnapshot | null | undefined {
    if (typeof history === 'undefined') return undefined;
    const current = history.state;
    if (!current || typeof current !== 'object'
      || !(TASK_PAGER_HISTORY_STATE in current)) return undefined;
    return (current as TaskBrowserHistoryState)[TASK_PAGER_HISTORY_STATE] ?? null;
  }

  private clearDetailLoadFailure(): void {
    this.detailLoadRetry = null;
    this.detailLoadError.set(null);
  }

  private failDetailLoad(error: unknown, taskLabel: string, retry: () => void, message?: string): void {
    const status = typeof error === 'object' && error !== null && 'status' in error
      ? Number((error as { status?: unknown }).status)
      : 0;
    this.detailLoadRetry = retry;
    const timedOut = typeof error === 'object' && error !== null
      && 'name' in error && (error as { name?: unknown }).name === 'TimeoutError';
    this.detailLoadError.set({
      taskLabel,
      message: message ?? (timedOut
        ? 'The detail request timed out. Retry to request the sections again.'
        : status === 404
        ? 'The task reference is no longer current. Retry to resolve its latest location.'
        : 'The detail request failed. Check the connection and try again.'),
    });
  }

  /** Bumps the request token and returns the new value. Use from advance handlers. */
  bumpOpenDetailToken(): number {
    return ++this.openDetailToken;
  }

  /**
   * Show a transient triage banner; auto-clears after `durationMs`.
   * Also raises a unified `info` notification so the same outcome shows
   * up in the shared notification stack — keeping the look consistent
   * with other app-wide feedback while the detail-anchored banner stays
   * for users focused on the panel.
   */
  showTriageToast(msg: string, durationMs = 3000): void {
    if (this.triageToastTimer) clearTimeout(this.triageToastTimer);
    this.triageToast.set(msg);
    this.triageToastTimer = setTimeout(() => {
      this.triageToast.set(null);
      this.triageToastTimer = null;
    }, durationMs);
    if (this.lastTriageNotificationId != null) {
      this.notifications.dismiss(this.lastTriageNotificationId);
    }
    this.lastTriageNotificationId = this.notifications.notify({
      message: msg,
      kind: 'info',
      durationMs,
    });
  }

  private dismissTriageToast(): void {
    if (this.triageToastTimer) clearTimeout(this.triageToastTimer);
    this.triageToastTimer = null;
    this.triageToast.set(null);
    if (this.lastTriageNotificationId != null) {
      this.notifications.dismiss(this.lastTriageNotificationId);
      this.lastTriageNotificationId = null;
    }
  }
}

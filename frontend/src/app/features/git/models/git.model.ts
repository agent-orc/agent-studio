/**
 * Cycle 9 git feature models. Lifted out of the kitchen-sink
 * `models/job.model.ts` per ADR-0034 + the architecture review. The
 * legacy file re-exports these so existing imports keep working;
 * new code should import from `features/git/models/git.model`
 * directly so the feature boundary stays visible.
 */

export interface GitFileChange {
  status: string;
  path: string;
  added: number;
  removed: number;
  /** The former path of a moved file. */
  oldPath?: string | null;
  binary?: boolean;
  /** The stored diff of this file stops at the per-file limit. */
  truncated?: boolean;
}

/** The change of a card against its base (`GET /tasks/{id}/commits/files`). */
export interface TaskChange {
  files: GitFileChange[];
  added?: number;
  removed?: number;
  /** Null when the commits of the card share no single base. */
  baseSha?: string | null;
  /** The commit whose file contents show the result. */
  headSha?: string | null;
  /** Set when a repair card brought the change to the integration branch. */
  landed?: { sha: string; repairKey: string | null; branch: string | null } | null;
}

/** One row of `GET /tasks/{id}/commits`. */
export interface TaskCommitRecord {
  sha: string;
  shortSha: string;
  authorDateUtc: string;
  subject: string;
  filesChanged: number;
  added: number;
  removed: number;
  kind?: 'built' | 'joined' | 'repaired';
}

export interface GitStatus {
  isRepo: boolean;
  branch: string | null;
  filesChanged: number;
  totalAdded: number;
  totalRemoved: number;
  files: GitFileChange[];
  error: string | null;
  /**
   * True when the live status was read from the task's own `task/<id>`
   * worktree (ASS-1731) rather than the project's main checkout. Drives the
   * header location label so the user can see *where* the shown tree lives:
   * `task/<id> (Worktree)` vs `<branch> (main checkout)`. Defaults false for
   * sequential runs and after the worktree is torn down.
   */
  isWorktree: boolean;
}

export interface GitProjectSummary {
  projectName: string;
  rootPath: string;
  isRepo: boolean;
  branch: string | null;
  filesChanged: number;
  totalAdded: number;
  totalRemoved: number;
}

/** Coarse branch classification used by the Project Hub Git View tree. */
export type GitBranchCategory = 'main' | 'develop' | 'feature' | 'task' | 'runner' | 'other';

/** Compact task-card link attached to a branch, checkout, or commit. */
export interface GitTaskBadge {
  taskKey: string;
  key: string;
  title: string;
  lane: string;
  runId?: string | null;
}

/**
 * One checkout of the project repository (primary or an ADR-0052 per-task
 * worktree) as reported by the backend inventory. Mirrors backend
 * `GitWorktreeEntry`. The concrete on-disk {@link path} is always present so
 * the Git View can show where each checkout lives.
 */
export interface GitWorktreeEntry {
  path: string;
  branch: string | null;
  headSha: string | null;
  headShortSha: string | null;
  isPrimary: boolean;
  isDetached: boolean;
  isBare: boolean;
  task?: GitTaskBadge | null;
}

/** One local, remote, or folded local-and-origin branch in the Git View inventory. */
export interface GitBranchEntry {
  name: string;
  category: GitBranchCategory;
  tipSha: string | null;
  tipShortSha: string | null;
  isCurrent: boolean;
  upstream: string | null;
  ahead: number;
  behind: number;
  lastCommitSubject: string | null;
  lastCommitAtUtc: string | null;
  worktreePath: string | null;
  isLocal?: boolean;
  hasRemote?: boolean;
  remoteTipSha?: string | null;
  tasks?: GitTaskBadge[];
}

/** One commit in the Git View recent-history list. Mirrors backend `GitCommitInfo`. */
export interface GitCommitEntry {
  sha: string;
  shortSha: string;
  authorDateUtc: string;
  author: string;
  subject: string;
  filesChanged: number;
  added: number;
  removed: number;
}

export interface GitCommitRef {
  name: string;
  kind: 'head' | 'branch' | 'tag' | 'ref' | string;
  isRemote: boolean;
}

export interface GitCommitPresence {
  inIntegration: boolean;
  inRelease: boolean;
  integrationBranch: string;
  releaseBranch: string;
}

export interface GitDeploymentMarker {
  target: 'backend' | 'runner' | 'frontend' | string;
  sha: string;
  shortSha: string;
}

export interface GitGraphCommit extends GitCommitEntry {
  body?: string;
  committer?: string;
  committerDateUtc?: string;
  parentShas: string[];
  refs: GitCommitRef[];
  tasks: GitTaskBadge[];
  presence: GitCommitPresence | null;
  deployments: GitDeploymentMarker[];
}

export interface GitHistoryPage {
  offset: number;
  pageSize: number;
  nextOffset: number | null;
  hasMore: boolean;
  commits: GitGraphCommit[];
}

export interface GitActiveCheckout {
  task: GitTaskBadge;
  branch: string | null;
  headSha: string | null;
  location: 'local' | 'remote' | string;
  runner: string;
  worktreePath: string | null;
  activeSince: string | null;
}

/**
 * Read-only branch / worktree / first graph-page inventory for one project.
 * Mirrors backend `GitProjectInventory`; fetched from
 * `GET /api/git/inventory?project=<name>` and consumed by the Project Hub Git
 * View. `isRepo === false` with a populated {@link error} is the empty/error
 * signal (unknown project, no configured repository, or a non-git folder).
 */
export interface GitProjectInventory {
  projectName: string;
  repositoryPath: string | null;
  isRepo: boolean;
  currentBranch: string | null;
  worktrees: GitWorktreeEntry[];
  branches: GitBranchEntry[];
  recentCommits: GitCommitEntry[];
  history?: GitHistoryPage | null;
  activeCheckouts?: GitActiveCheckout[];
  deployments?: GitDeploymentMarker[];
  error: string | null;
}

export type IntegrationQueueState =
  | 'merged'
  | 'waiting'
  | 'conflict'
  | 'skipped'
  | 'legacy-unverifiable'
  | 'superseded';

export interface IntegrationQueueItem {
  taskId: string;
  taskKey: string;
  title: string;
  lane: string;
  stateSince: string;
  status: IntegrationQueueState;
  mergeSha: string | null;
  reason: string | null;
}

export interface PublisherMergeItem {
  taskKey: string;
  title: string | null;
  sha: string;
  shortSha: string;
  integratedAt: string;
  publisher: string;
  subject: string;
}

export interface PromotionTaskItem {
  taskKey: string;
  title: string | null;
  sha: string;
  shortSha: string;
  subject: string;
}

export interface PromotionDiffView {
  fromRef: string;
  toRef: string;
  fromSha: string | null;
  toSha: string | null;
  tasks: PromotionTaskItem[];
  files: GitFileChange[];
  filesChanged: number;
  added: number;
  removed: number;
}

/** Remote-ref-derived merge queue, publisher history, and release delta. */
export interface ProjectIntegrationView {
  project: string;
  isRepo: boolean;
  integrationRef: string;
  releaseRef: string;
  integrationHeadSha: string | null;
  releaseHeadSha: string | null;
  capturedAt: string;
  queue: IntegrationQueueItem[];
  publisherMerges: PublisherMergeItem[];
  promotion: PromotionDiffView;
  error: string | null;
}

/**
 * Git-Management cleanup (AGT-2009). Mirrors backend `GitCleanupService` models.
 * The plan is a read-only dry-run preview; execution acts on an operator-confirmed
 * subset and only ever removes GEMERGTES (AGT-1945 invariant).
 */
export type CleanupTargetKind = 'localBranch' | 'remoteBranch' | 'backupRef' | 'staleWorktree';
export type CleanupMergeStatus = 'merged' | 'unmerged' | 'notApplicable';

/** One row of the cleanup dry-run preview. Mirrors backend `CleanupCandidate`. */
export interface CleanupCandidate {
  kind: CleanupTargetKind;
  name: string;
  remote: string | null;
  tipSha: string | null;
  tipShortSha: string | null;
  mergeStatus: CleanupMergeStatus;
  /** True only when the item is provably safe to delete (merged / stale). */
  eligible: boolean;
  /** Merge evidence when eligible; why-kept reason otherwise. */
  reason: string;
}

/** The cleanup dry-run plan for one project. Mirrors backend `GitCleanupPlan`. */
export interface GitCleanupPlan {
  projectName: string;
  repositoryPath: string | null;
  isRepo: boolean;
  integrationBranch: string;
  candidates: CleanupCandidate[];
  error: string | null;
}

/** One confirmed item posted to the execute endpoint. Mirrors backend `CleanupExecutionItem`. */
export interface CleanupExecutionItem {
  kind: CleanupTargetKind;
  name: string;
  remote: string | null;
}

/** Per-item outcome of an executed cleanup. Mirrors backend `CleanupActionOutcome`. */
export interface CleanupActionOutcome {
  kind: CleanupTargetKind;
  name: string;
  remote: string | null;
  deleted: boolean;
  reason: string;
}

/** Result report of an executed cleanup. Mirrors backend `GitCleanupResult`. */
export interface GitCleanupResult {
  projectName: string;
  integrationBranch: string;
  isRepo: boolean;
  deletedCount: number;
  keptCount: number;
  actions: CleanupActionOutcome[];
  error: string | null;
}

/**
 * Stale-branch sweep (AGT-2794). The sweep classifies every remote ref of a
 * project repository through the shared retention policy and reports what it
 * would (or did) reclaim. Mirrors the backend records in
 * `backend/Features/Git/BranchSweep/`.
 */
export type BranchSweepMode = 'report-only' | 'reclaim';

/** Ref class the sweep groups by. Mirrors backend `BranchSweepClasses`. */
export type BranchSweepClass =
  | 'task'
  | 'runner'
  | 'delivery'
  | 'results'
  | 'salvage'
  | 'quarantine'
  | 'protected'
  | 'unmanaged';

/** One classified remote ref. Mirrors backend `BranchSweepCandidate`. */
export interface BranchSweepCandidate {
  ref: string;
  class: BranchSweepClass;
  taskKey: string | null;
  taskState: string | null;
  tipSha: string;
  tipShortSha: string;
  tipCommittedAtUtc: string | null;
  ageDays: number | null;
  containedInMain: boolean;
  containedInDevelop: boolean;
  referencedByOpenCard: boolean;
  /** Retention-policy decision name, e.g. `Delete`, `AbandonedRefAged`, `TooYoung`. */
  decision: string;
  /** True only when the shared retention policy allows deleting this ref. */
  eligible: boolean;
  reason: string;
}

/** Counts for one ref class. Mirrors backend `BranchSweepClassTotals`. */
export interface BranchSweepClassTotals {
  class: BranchSweepClass;
  total: number;
  eligible: number;
  kept: number;
  deleted: number;
}

/** One age-histogram column. Mirrors backend `BranchSweepAgeBucket`. */
export interface BranchSweepAgeBucket {
  label: string;
  refs: number;
}

/** Per-ref outcome of a deletion pass. Mirrors backend `BranchSweepDeletion`. */
export interface BranchSweepDeletion {
  ref: string;
  class: BranchSweepClass;
  tipSha: string;
  deleted: boolean;
  reason: string;
}

/** Per-class retention windows in days. Mirrors backend `BranchRetentionWindows`. */
export interface BranchRetentionWindows {
  taskDays: number;
  salvageDays: number;
  quarantineDays: number;
  abandonedDays: number;
  resultDays: number;
}

/** One sweep run. Mirrors backend `BranchSweepReport`. */
export interface BranchSweepReport {
  project: string;
  repositoryPath: string | null;
  mode: BranchSweepMode;
  startedAtUtc: string;
  completedAtUtc: string;
  windows: BranchRetentionWindows;
  refsBefore: number;
  refsAfter: number;
  totals: BranchSweepClassTotals[];
  ageHistogram: BranchSweepAgeBucket[];
  candidates: BranchSweepCandidate[];
  deletions: BranchSweepDeletion[];
  error: string | null;
}

/** One ref confirmed for deletion. Mirrors backend `BranchSweepExecutionItem`. */
export interface BranchSweepExecutionItem {
  ref: string;
  tipSha: string;
}

/** Result of an operator-confirmed execute. Mirrors backend `BranchSweepExecutionResult`. */
export interface BranchSweepExecutionResult {
  project: string;
  isRepo: boolean;
  deletedCount: number;
  keptCount: number;
  actions: BranchSweepDeletion[];
  error: string | null;
}

/** Per-project sweep settings. Mirrors backend `BranchSweepSettingsResponse`. */
export interface BranchSweepSettings {
  project: string;
  mode: BranchSweepMode;
  windows: BranchRetentionWindows;
  defaults: BranchRetentionWindows;
}

/**
 * Repository hygiene snapshot. Mirrors backend `GitHygieneStatus`.
 *
 * Used by:
 *  - the project header dirty/unpushed badge (project-level fields only),
 *  - the job-detail review/completed hygiene strip (with the `job` overlay).
 *
 * Fetched from `GET /api/git/hygiene?project=<name>` (project) and
 * `GET /api/tasks/{id}/git/hygiene` (job). Both endpoints cache server-side
 * for ~3 s.
 */
export interface GitHygieneStatus {
  projectName: string;
  repoRoot: string | null;
  isRepo: boolean;
  branch: string | null;
  upstream: string | null;
  hasUpstream: boolean;
  ahead: number;
  behind: number;
  isDirty: boolean;
  stagedCount: number;
  unstagedCount: number;
  untrackedCount: number;
  lastCommitSha: string | null;
  lastCommitShortSha: string | null;
  lastCommitSubject: string | null;
  lastCommitAtUtc: string | null;
  job: TaskHygieneContext | null;
  error: string | null;
}

/**
 * Per-task hygiene overlay. Task-scoped fields only - repo-level
 * signals (ahead of upstream, push pending, untracked files in the
 * repo root) live on the surrounding {@link GitHygieneStatus} fields
 * and belong on the project-level surface, never on a per-task
 * detail page.
 */
export interface TaskHygieneContext {
  jobId: string;
  state: string;
  jobInfoCommitPresent: boolean;
  stampedCommitSha: string | null;
  acceptedTaskUncommitted: boolean;
}

export interface TaskCommitInfo {
  sha: string;
  shortSha: string;
  message: string;
  /** Registered repository id or remote URL that owns this commit. */
  repository?: string | null;
  filesChanged: number;
  files: string[];
  at: string;
  /**
   * How this commit was attributed to the task (ADR "Commit-Attribution-Regel").
   * One of `automatic` or `legacy` when the rule engine has not yet stamped it.
   */
  attribution?: string;
  /** Confidence of an automatic attribution (0..1); absent otherwise. */
  confidence?: number;
  /** Immutable delivery-generation identity stamped by remote attribution. */
  runAttemptId?: string | null;
  /** Runner that produced this delivery generation. */
  runnerId?: string | null;
  /** Result SHA fencing this delivery generation. */
  resultSha?: string | null;
  /** Result or task branch used to derive this commit. */
  branch?: string | null;
  /**
   * Attempt that replaced this historical commit. Superseded commits remain
   * selectable as history but are excluded from the current aggregate diff.
   */
  supersededByAttempt?: string | null;
  /** Exact replacement SHA produced by a conflict-free platform rebase. */
  supersededBySha?: string | null;
  /**
   * Completed-push backstop bookkeeping (distinct from `supersededBySha`
   * /`supersededByAttempt`): `"superseded"` when the commit is not reachable
   * from the card's integrated result and will never be pushed again,
   * `"push-rejected"` when the remote rejected it as non-fast-forward through
   * the full retry backoff. Absent while the commit is a normal push
   * candidate.
   */
  pushStatus?: string | null;
  /** Count of consecutive non-fast-forward push rejections recorded for this commit. */
  pushAttempts?: number;
  /** Earliest time the backstop may retry a backed-off rejection. */
  pushNextRetryAt?: string | null;
  /** Git error text from the most recent non-fast-forward rejection. */
  pushError?: string | null;
}

export interface TaskCommitDetail {
  commit: TaskCommitInfo | null;
  files: GitFileChange[];
}

/**
 * Commit-provenance & landed-state (ASS-1724). The derived view returned by
 * `GET /api/tasks/{id}/provenance`: persisted append-only facts (branch, base,
 * transitions, merge) plus everything recomputed live off the git graph
 * (landedState, ladder, per-commit membership). Never persisted; always read
 * fresh because develop/main move under it.
 */
export type LandedState = 'on-branch-only' | 'merged-to-develop' | 'released-to-main';

export interface TaskProvenanceTransition {
  lane: string;
  atUtc: string;
  branchTip: string | null;
  workBranchHead: string | null;
}

export interface TaskProvenanceMerge {
  mergeCommit: string | null;
  workBranchHeadBefore: string | null;
  workBranchHeadAfter: string | null;
  atUtc: string;
}

/**
 * The landed-ladder rungs: task/<id> -> develop @sha -> main @sha, each with
 * the live "HEAD now" SHA and whether the task's work has reached that rung.
 */
export interface TaskLandedLadder {
  branch: string;
  branchTip: string | null;
  integrationBranch: string;
  integrationHead: string | null;
  mergedToIntegration: boolean;
  releaseBranch: string;
  releaseHead: string | null;
  releasedToRelease: boolean;
}

/** One commit in the task's merge-set with its branch membership. */
export interface TaskCommitMembership {
  sha: string;
  shortSha: string;
  message: string;
  onTaskBranch: boolean;
  alsoOnIntegration: boolean;
  alsoOnRelease: boolean;
}

export interface TaskProvenanceView {
  branch: string;
  base: string | null;
  transitions: TaskProvenanceTransition[];
  merge: TaskProvenanceMerge | null;
  landedState: LandedState;
  ladder: TaskLandedLadder;
  commits: TaskCommitMembership[];
  /**
   * AGT-3318: absent or null for the legacy live-Git read. Under derived
   * source facts, `warming` means a reachability fact is still being produced
   * and the card does not read as landed yet.
   */
  sourceFacts?: 'ready' | 'warming' | 'unavailable' | null;
}

/**
 * The persisted provenance record, mirroring backend `TaskProvenance`. This is
 * the append-only fact block stored on `task.json` and surfaced on every board
 * card via `TaskInfo.provenance` - NOT the live-derived {@link TaskProvenanceView}
 * (which is only fetched per-task for the detail git pane).
 *
 * The card reads worktree lifecycle context from this record:
 *  - a real `task/<id>` worktree branch exists iff some transition carries a
 *    non-null `branchTip` (sequential runs in the shared checkout never cut one);
 *  - the newest transition's `branchTip` is the CURRENT attempt's tip, so a
 *    reissue points at the live worktree, not an earlier run;
 *  - `merge.mergeCommit` is historical attempt evidence written by the
 *    merge-into-develop step. It does not prove current target membership;
 *    accepted-card status comes from {@link TaskIntegrationStatus}.
 */
export interface TaskProvenanceRecord {
  branch: string;
  base: string | null;
  transitions: TaskProvenanceTransition[];
  merge: TaskProvenanceMerge | null;
}

/**
 * Compact, always-on board-card merge signal (AGT-2046). Mirrors backend
 * `TaskMergeSignal` and ships on every board card via `TaskInfo.mergeSignal`,
 * so the card renders a two-segment `[develop|main]` indicator without the
 * per-task graph query the detail header pays. Uses the same
 * worktree -> develop -> main semantics as {@link LandedState}: `inIntegration`
 * == the task's anchor is an ancestor of develop, `inRelease` == an ancestor of
 * main. Computed batched + cached per repository on the backend (never per
 * card). Null on cards with no committed/merged anchor yet.
 */
export interface TaskMergeSignal {
  /** The task's worktree branch name, for the card's branch chip + tooltip. */
  branch: string;
  /** True when the work is folded into the integration branch (develop). Absent on a board card when false. */
  inIntegration: boolean;
  /** True when the work has reached the release branch (main). Absent on a board card when false. */
  inRelease: boolean;
  /** Integration branch the signal was computed against (usually "develop"). */
  integrationBranch: string;
  /** Release branch the signal was computed against (usually "main"). */
  releaseBranch: string;
  /** Short attributed SHA proving develop membership; null when not in develop. */
  integrationSha: string | null;
  /** Short SHA of the anchor that reached main; null when not in main. */
  releaseSha: string | null;
}

/**
 * One of the discrete integration verdicts (AGT-2202; `partial` added AGT-2171
 * fix, `merged-locally` added AGT-2849).
 */
export type IntegrationStatusValue =
  | 'integrated'
  | 'not-applicable'
  | 'merged-locally'
  | 'partial'
  | 'pending'
  | 'conflict-skipped'
  | 'no-branch';

/**
 * AGT-2849 - mirrors backend `IntegrationStatuses.IsMerged`. True when the
 * delivery is in the integration branch graph, whether or not the push has
 * published it yet. Acceptance-boundary UI asks this question: the merge is
 * done and re-running it changes nothing, so the card must not offer to merge
 * again or call the delivery unintegrated. Ask for `'integrated'` itself only
 * where the claim is that the delivery has landed for everyone; the badge keeps
 * that distinction visible.
 */
export function isMergedIntegrationStatus(status: string | null | undefined): boolean {
  return status === 'integrated' || status === 'merged-locally';
}

/**
 * AGT-2202 - the honest, git-derived integration verdict for an accepted card
 * (5-human-review / 6-completed / 7-archive): is this task's work actually folded
 * into the integration branch (develop)? Mirrors backend `TaskIntegrationStatus`
 * and ships via `TaskInfo.integration`. It is computed from attributed-commit
 * membership at the current target HEAD, batched and cached per repository.
 * `deliveryRef` comes from the same durable resolver truth used by acceptance,
 * so remote runner refs and evidenced local task refs render uniformly. Lane
 * state and remembered merge attempts are not membership inputs. Null on cards
 * not in an accepted lane.
 */
export interface TaskIntegrationStatus {
  /** integrated | not-applicable | merged-locally | partial | pending | conflict-skipped | no-branch. */
  status: IntegrationStatusValue;
  /** Actual delivery ref from card truth; null only when no ref is evidenced. */
  deliveryRef: string | null;
  /** Short attributed SHA proving target-branch membership; null unless integrated. */
  sha: string | null;
  /** Integration branch the verdict was computed against (usually "develop"). */
  integrationBranch: string;
  targetRefFingerprint?: string | null;
  /** Membership evidence or the reason it is not integrated. Tooltip + audit only. */
  detail: string | null;
  /** A failed Git reach check is a host question, not evidence of a missing merge. */
  reachUnavailable?: boolean;
  /** Typed current failure from the durable accepted-integration pipeline step. */
  failure?: TaskIntegrationFailure | null;
  /** Repository-scoped commit membership, including multi-repository deliveries. */
  repositories?: TaskRepositoryIntegrationStatus[];
  /** Compact board labels when repository commit arrays are loaded only in detail. */
  repositoryLabel?: string | null;
  repositoryDetail?: string | null;
  /**
   * AGT-2817 - the deployment half of the answer: is the delivery also
   * contained in the released line? `null` means there is no repository
   * evidence to roll up, which reads as "not yet checked", never as "no".
   */
  released?: boolean | null;
  /** Release branch `released` was computed against (usually "main"). */
  releaseBranch?: string;
  /**
   * AGT-3002 - whether a gate passed on the tree that carries this delivery.
   * Present only on a merged status; `null` on a legacy card without any
   * integration record, which reads as "unknown", never as unverified.
   */
  verification?: TaskIntegrationVerification | null;
}

/** Mirrors backend `IntegrationVerificationStates`. */
export type IntegrationVerificationState = 'integrated-verified' | 'integrated-unverified';

/** AGT-3002 - the gate evidence behind a merged card. Mirrors backend `TaskIntegrationVerification`. */
export interface TaskIntegrationVerification {
  state: IntegrationVerificationState;
  /** Exact integration-branch SHA the verdict is about, when known. */
  sha?: string | null;
  /** gate-receipt | integration-record | gate-run | merge-gate | gate-not-applicable | none. */
  evidence?: string | null;
  /** Verdict of the gate behind the evidence, when one ran. */
  gateVerdict?: string | null;
  /** A gate reached a product verdict on the tree and it failed. */
  gateFailed?: boolean;
  reason?: string | null;
}

export interface TaskRepositoryIntegrationStatus {
  repository: string;
  commits: TaskRepositoryCommitMembership[];
  integrationBranch: string;
  releaseBranch: string;
  onIntegrationBranch: boolean;
  onReleaseBranch: boolean;
  detail: string;
}

export interface TaskRepositoryCommitMembership {
  sha: string;
  onIntegrationBranch: boolean;
  onReleaseBranch: boolean;
}

/** Mirrors `AgentStudio.TaskServer.Contracts.RunFailureClass` (AGT-2749). */
export type RunFailureClass = 'unknown' | 'product' | 'infrastructure' | 'quota';

export interface TaskIntegrationFailure {
  /** Stable machine-readable failure class. */
  code: string;
  /** Concise card label. */
  label: string;
  /** Operator-facing explanation without raw exception wording. */
  reason: string;
  stage?: string | null;
  evidenceExcerpt?: string | null;
  /** Whether the focused rebase recovery action can resolve this class. */
  rebaseRecoveryAvailable: boolean;
  /** AGT-3695: only the publication is missing; Retry integration replays it without a new review. */
  replayAvailable?: boolean;
  /**
   * AGT-2749: whether the shared taxonomy attributes this failure to the
   * reviewed change, the host, or the provider account. `infrastructure` and
   * `quota` are requeued instead of parked; absent on legacy records.
   */
  failureClass?: RunFailureClass;
  /** Stable signature slug behind `failureClass` (e.g. `git-network-timeout`). */
  failureSignature?: string;
  /** Structured evidence for a three-stage integration conflict. */
  conflictReport?: {
    integrationBranch: string;
    integrationTipSha: string;
    deliverySha: string;
    stages: {
      stage: string;
      outcome: string;
      conflictedFileCount: number;
      stoppedCommitSha?: string | null;
      stoppedCommitNumber?: number | null;
      totalCommits?: number | null;
    }[];
    conflictedFileCount: number;
    conflictedFiles: string[];
    conflictedFilesTruncated: boolean;
  } | null;
}

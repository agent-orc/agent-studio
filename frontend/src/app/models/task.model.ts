export type CliType = 'claude' | 'codex' | 'gemini';
export const CLI_TYPES: CliType[] = ['claude', 'codex', 'gemini'];

/**
 * Single source of truth for lane / task-state keys. Mirrors backend
 * `TaskStates` (src/AgentTaskboard.Shared/Models/TaskModels.cs) one-for-one.
 * Every lane literal in frontend prod code routes through this constant so a
 * future lane rename is a two-place value change (here + backend `TaskStates`)
 * plus a data migration, not a 27-file string hunt.
 */
export const TaskState = {
  Backlog: '0-backlog',
  Preparation: '1-preparation',
  OrchestratorPrep: '1a-orchestrator-prep',
  Ready: '2-ready',
  Progress: '3-progress',
  FailedPickup: '3a-failed-pickup',
  CodeNotComplete: '3b-code-not-complete',
  AutoReview: '4-auto-review',
  Escalated: '5e-escalated',
  HumanReview: '5-human-review',
  Completed: '6-completed',
  Archive: '7-archive',
} as const;

/** Union of the canonical lane-key string literals. */
export type TaskStateKey = (typeof TaskState)[keyof typeof TaskState];
export const isTerminalTaskState = (state: string): boolean => state === TaskState.Completed || state === TaskState.Archive;

/** All canonical lane keys, in board order. */
export const ALL_TASK_STATES: readonly TaskStateKey[] = Object.values(TaskState);

/** One requested state transition in an asynchronous batch-move job. */
export interface BatchMoveItemInput {
  jobId: string;
  watchPath: string;
  targetState: string;
  runIntent?: 'revoke' | 'steer';
}

/** Final outcome for one batch item, available as soon as that item finishes. */
export interface BatchMoveJobItemResult {
  index: number;
  jobId: string;
  status: string;
  message: string | null;
  durationMs: number;
}

/** Server-side timings for diagnosing filesystem, scanner, lock, and Git cost. */
export interface BatchMoveJobMetrics {
  totalDurationMs: number;
  itemMoveDurationMs: number;
  laneLockAcquisitions: number;
  laneLockWaitMs: number;
  laneLockHeldMs: number;
  scannerInvalidations: number;
  scannerRefreshes: number;
  scannerRefreshMs: number;
  gitProcesses: number;
  gitProcessMs: number;
}

export type BatchMoveJobStatus = 'queued' | 'running' | 'completed' | 'failed';

/** Progress snapshot returned by the asynchronous batch-move endpoints. */
export interface BatchMoveJobResponse {
  id: string;
  status: BatchMoveJobStatus;
  total: number;
  completed: number;
  succeeded: number;
  failed: number;
  results: BatchMoveJobItemResult[];
  metrics: BatchMoveJobMetrics;
  message: string | null;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
}

// Cycle 9i: this file is the canonical "shared kernel" — TaskInfo,
// TaskDetail, GroupedJobs, CliExecution, etc. Feature-specific types
// (git, tokens, orchestrator, screenshots, claude, run-timeline,
// session-events, project-chat, roadmap, quota, cli, project-token-usage)
// live under their own `features/X/models/` and are accessed via the
// feature barrel. The two `import type` lines below let TaskInfo's
// own field types reference feature-owned shapes without copying them.
import type { RemedyAction } from './remedy-action.model';
import type { TaskCommitInfo, TaskProvenanceRecord, TaskMergeSignal, TaskIntegrationStatus } from '../features/git';
import type { TaskTokenSummary } from '../domain/tokens/task-token-summary.model';
import type { ContextUsageMetric, TaskExecutionLocation } from '../domain/tasks/task-primitives';

// Shared task primitives live in domain/tasks (AGT-5001, layering slice F04).
export type {
  RemoteDispatchRejection,
  TaskExecutionLocation,
  TaskExecutionState,
} from '../domain/tasks/task-primitives';
import type { OrchestratorLogEntry, OrchestratorSession } from '../features/orchestrator';

/** One row in `logs/session-events.jsonl` for a job. */
// (SessionEvent + SessionEventsResponse now in features/session-events/models; re-exported below)

/**
 * One CLI invocation between two user inputs - the unit of conversation
 * the protocol-pane run timeline renders. Backed by RunRecord on the
 * backend (see backend/Services/Runner/RunTimeline.cs). lineStart /
 * lineEnd are 1-based indices into cli-output.log so the drill-down
 * activity-log filter does not have to re-derive the boundaries.
 */
// (Run timeline / commits / files / diff now in domain/tokens/run-timeline.model.ts, re-exported by features/run-timeline)

// (GitProjectSummary, GitHygieneStatus, TaskHygieneContext now in features/git/models/git.model.ts; re-exported above)

/** Mirrors backend `TaskIntegrationRecord`. */
export interface TaskIntegrationRecord {
  id: string;
  classification: string;
  recordedAtUtc?: string | null;
  acceptedAtUtc?: string | null;
  integrationBranch?: string | null;
  commitShas?: string[];
  evidence?: string | null;
}

/**
 * AGT-3045 - the newest `integrated-*` integration record, or null. Such a
 * record means the card delivered through an operator merge even when no
 * commit is attributed yet.
 */
export function latestIntegratedRecord(
  records: readonly TaskIntegrationRecord[] | null | undefined,
): TaskIntegrationRecord | null {
  const integrated = (records ?? []).filter(record => record.classification?.startsWith('integrated-'));
  return integrated.length > 0 ? integrated[integrated.length - 1] : null;
}

/** Tooltip naming the integration record: id, branch, and an evidence excerpt. */
export function integrationRecordTooltip(record: TaskIntegrationRecord): string {
  const evidence = (record.evidence ?? '').trim();
  const excerpt = evidence.length > 160 ? `${evidence.slice(0, 157)}...` : evidence;
  return [
    'Integrated via operator merge; no commit is attributed to this task yet.',
    `Record: ${record.id}`,
    `Branch: ${record.integrationBranch || 'unknown'}`,
    excerpt ? `Evidence: ${excerpt}` : null,
  ].filter((line): line is string => !!line).join('\n');
}

/**
 * AGT-2817 - the three grounds on which a card may claim completion. Mirrors
 * backend `CompletionClaimBases`.
 */
export type CompletionClaimBasis =
  | 'integrated-delivery'
  | 'deliverable-without-code'
  | 'operator-override';

/**
 * AGT-2817 - the recorded completion claim. Written by the completion contract
 * on the move into `6-completed` and replaced, never appended, so the card
 * always states its current grounds. Mirrors backend `TaskCompletionClaim`.
 */
/** AGT-4743: an operator asks the Owner to archive a card whose delivery is not integrated. */
export interface TaskArchiveRequest {
  requestedBy: string;
  reason: string;
  requestedAt: string;
  integrationStatus: string | null;
}

export interface TaskCompletionClaim {
  basis: CompletionClaimBasis;
  /** Human-readable evidence for `basis`, shown next to the completion claim. */
  evidence: string;
  /** Verbatim operator reason. Present only for `operator-override`. */
  reason?: string | null;
  /** Who moved the card into the delivered lane. */
  actor?: string | null;
  /**
   * AGT-3621: set when the system gave the Human Review verdict in a person's
   * place; completes "Accepted automatically by …". Null for a person's acceptance.
   */
  acceptedAutomaticallyBy?: string | null;
  currentBriefVersion?: string | null;
  deliveryBriefVersion?: string | null;
  reviewBriefVersion?: string | null;
  contentAspect?: string | null;
  contentStatus?: string | null;
  contentSummary?: string | null;
  contentEvidenceChecked?: string | null;
  contentMissing?: string | null;
  ranAspects?: string[];
  skippedAspects?: string[];
  /** Delivery commit that proved containment; present only for `integrated-delivery`. */
  commitSha?: string | null;
  resultSha?: string | null;
  deliveryEpoch?: string | null;
  targetRefFingerprint?: string | null;
  /** Integration branch the containment answer was computed against. */
  integrationBranch?: string | null;
  /** Repository-relative Dossier path for a code-free deliverable. */
  deliverablePath?: string | null;
  /** Dossier or workbench key for a code-free deliverable. */
  deliverableKey?: string | null;
  recordedAt?: string | null;
}

/** Containment and release membership of one attributed commit. */
export interface TaskDeliveryCommitAnswer {
  sha: string;
  shortSha: string;
  onIntegrationBranch: boolean;
  onReleaseBranch: boolean;
  /** One of the three supersession states; `next-attempt` renders as pending, never as replaced. */
  supersession: 'current' | 'replacement-pending' | 'replaced';
}

/**
 * AGT-2817 - the per-card deployment answer from
 * `GET /api/tasks/{id}/delivery-claim`. Containment decides `integrated`;
 * `hasIntegrationRecord` is reported beside it as a cache, never instead of it.
 * `released` is `null` when there is no repository evidence to roll up, which
 * reads as "not yet checked".
 */
export interface TaskDeliveryClaimAnswer {
  studioLive?: { state: string; revision: string | null; sinceUtc: string | null } | null;
  taskKey: string;
  jobId: string;
  lane: string;
  deliveryRef: string | null;
  integrationBranch: string;
  releaseBranch: string;
  containmentStatus: string;
  integrated: boolean;
  released: boolean | null;
  integratedSha: string | null;
  /** The curated `merge(KEY): ...` commit that carried the delivery; null when none can be named. */
  mergeCommit: string | null;
  mergeSubject: string | null;
  mergedAt: string | null;
  hasIntegrationRecord: boolean;
  class: string;
  findings: string[];
  completionClaim: TaskCompletionClaim | null;
  contentReview?: {
    mode: string | null;
    currentBriefVersion: string;
    deliveryBriefVersion: string | null;
    reviewBriefVersion: string | null;
    requiredAspect: string;
    contentStatus: string | null;
    contentSummary: string | null;
    reviewAttemptId?: string | null;
    reviewedAtUtc?: string | null;
    runAttemptId?: string | null;
    reportRef?: string | null;
    evidenceChecked: string | null;
    missing: string | null;
    ranAspects: string[];
    skippedAspects: string[];
  } | null;
  commits: TaskDeliveryCommitAnswer[];
  detail: string | null;
}

/**
 * Card kind: `task` is an ordinary card; `decision` (AGT-2795) is a request the named decider resolves by
 * choosing an option. A decision card never enters a runner lane.
 */
export type TaskKind = 'task' | 'decision';

/**
 * Lifecycle of a decision card. Mirrors backend `DecisionStatuses`: the card
 * status is `pending` or `decided`; `requested` is a legacy spelling of
 * pending and `reopened` appears only on history entries.
 */
export type DecisionStatus = 'pending' | 'decided' | 'requested' | 'reopened';

/** One choosable option on a decision card. Mirrors backend `DecisionOption`. */
export interface DecisionOption {
  id: string;
  label: string;
  consequences?: string | null;
  effort?: string | null;
  risk?: string | null;
}

/** Append-only decide / reopen entry. Mirrors backend `DecisionHistoryEntry`. */
export interface DecisionHistoryEntry {
  status: DecisionStatus;
  optionId?: string | null;
  rationale?: string | null;
  actor: string;
  at: string;
  note?: string | null;
  applyOutcome?: string | null;
}

/**
 * Structured content of a `decision` card. Mirrors backend `DecisionContent`:
 * the question, options, recommendation, decider, due date, dependants, and
 * the recorded choice once decided. `recordPath` is the project-wiki path of
 * the decision record written on decide.
 */
export interface DecisionContent {
  question: string;
  options: DecisionOption[];
  recommendedOptionId?: string | null;
  recommendationReason?: string | null;
  /** Client identity id, `role:<name>`, or `operator` (any operator). */
  decider: string;
  dueDate?: string | null;
  dependants?: string[];
  status: DecisionStatus;
  chosenOptionId?: string | null;
  /** AGT-5592: the rationale is the answer in the decider's own words; no option was chosen. */
  ownAnswer?: boolean;
  rationale?: string | null;
  decidedBy?: string | null;
  decidedAt?: string | null;
  reopenNote?: string | null;
  recordPath?: string | null;
  history?: DecisionHistoryEntry[];
}

/** Response of `POST /api/tasks/{id}/decision` and `/decision/reopen`. */
export interface DecisionActionResponse {
  decision: DecisionContent;
  targetState: string;
}

/**
 * Task execution mode. Mirrors backend `TaskModes`. `coding` is the default
 * read-write mode; `planning` and `research` produce read-only reports;
 * `concept` authors one repository dossier; and `research` permits web access
 * by default.
 */
export type TaskMode = 'coding' | 'planning' | 'research' | 'concept';

export interface NeedsInputStatus {
  /** Verbatim final assistant message before TASK_NEEDS_INPUT, capped at 16 KiB. */
  message: string;
  firstLine: string;
  runAttemptId: string;
  salvageBranch: string | null;
  artifactPath: string;
}

/**
 * F34 — structured cross-references between tasks, keyed by F33 stable keys
 * (e.g. `ATP-19`). Mirrors backend `TaskReferences`. Four relation kinds:
 * `dependsOn` (target must be complete before this is workable; an object edge
 * can additionally require explicit release),
 * `relatedTo` (thematic, non-blocking), `blockedBy` (currently blocked),
 * `supersedes` (this task replaces an obsolete target).
 */
export interface TaskDependencyReference {
  key: string;
  releaseGate?: boolean;
  requiresCompletion?: boolean;
}

/** Plain edges stay strings; completion and release gates use the object shape. */
export type TaskDependency = string | TaskDependencyReference;

export function taskDependencyKey(dependency: TaskDependency): string {
  return typeof dependency === 'string' ? dependency : dependency.key;
}

export function taskDependencyRequiresRelease(dependency: TaskDependency): boolean {
  return typeof dependency !== 'string' && dependency.releaseGate === true;
}

export interface TaskReferences {
  dependsOn: TaskDependency[];
  /** Complete keys for board filtering; detailed edges remain capped on cards. */
  dependsOnKeys?: string[];
  relatedTo: string[];
  blockedBy: string[];
  supersedes: string[];
  /** Origin tasks carried by an orchestrator-created follow-up. */
  followUpOf?: string[];
  /** Follow-up tasks raised from this origin. */
  raisedFollowUps?: string[];
  /** Stable project-scoped document reference keys. */
  workbenches?: string[];
}

export interface RelatedWikiPage {
  relPath: string;
  title: string;
  linkedAt: string;
  source: 'auto' | 'manual';
  exists?: boolean | null;
}

/** Task and document relation kinds, in display order. */
export type TaskReferenceKind = 'dependsOn' | 'relatedTo' | 'blockedBy' | 'supersedes' | 'followUpOf' | 'raisedFollowUps' | 'workbenches';
export const TASK_REFERENCE_KINDS: TaskReferenceKind[] = [
  'dependsOn',
  'relatedTo',
  'blockedBy',
  'supersedes',
  'followUpOf',
  'raisedFollowUps',
  'workbenches',
];

/**
 * One incoming reference returned by `GET /api/tasks/{id}/dependents`.
 * Mirrors backend `TaskReferenceLink`: a task (`sourceJobId` / `sourceKey`)
 * points at the queried key via `kind`. Carries enough of the source task to
 * render a chip and route to it without a second lookup.
 */
export interface TaskReferenceLink {
  sourceKey: string | null;
  sourceJobId: string;
  sourceTitle: string;
  sourceState: string;
  sourceWatchPath: string;
  kind: TaskReferenceKind | string;
  /**
   * AGT-2709: true when the incoming `dependsOn` edge carries
   * `releaseGate: true`, i.e. the source stays blocked until the queried task
   * carries its explicit `released` flag. Always false for other relation kinds.
   */
  releaseGate?: boolean;
}

/**
 * AGT-2029: one resolved (or unresolved) waits-on dependency. Mirrors backend
 * `WaitsOnItem`. Carries enough of the target task for the card chip to render
 * its state and route to it - including targets in lanes the board snapshot
 * omits (e.g. archived), which is why the backend resolves this server-side.
 */
export interface WaitsOnItem {
  key: string;
  resolved: boolean;
  fulfilled: boolean;
  releaseGate?: boolean;
  requiresCompletion?: boolean;
  fulfillmentRule?: 'completion' | 'explicit-release' | 'integrated-delivery' | 'delivery-integration' | 'merge-round';
  targetReleased?: boolean;
  waitingForRelease?: boolean;
  /**
   * AGT-2818: true when this edge can never be fulfilled by anything the system
   * does on its own - today, a release gate whose target is archived and was
   * never released. "Waiting for release" and "this gate can never open" are
   * different sentences. Additive to `waitingForRelease`, because the way out
   * is still an explicit release.
   */
  unsatisfiable?: boolean;
  /** One sentence naming why `unsatisfiable` is set. Empty when it is not. */
  unsatisfiableReason?: string;
  /** AGT-2795: this unresolved edge waits on a pending decision card. */
  pendingDecision?: boolean;
  targetJobId?: string | null;
  targetTitle?: string | null;
  targetState?: string | null;
  targetWatchPath?: string | null;
}

/**
 * AGT-2029: read-time waits-on status derived from `references.dependsOn`
 * against the whole workspace (all projects, all lanes incl. archive). Mirrors
 * backend `WaitsOnStatus`. Present only on cards that have dependsOn edges;
 * drives the state-aware, navigable dependency chip on the board card.
 */
export interface WaitsOnStatus {
  items: WaitsOnItem[];
  /** Full edge count when the board summary carries only the first few labels. */
  itemCount?: number;
  openCount?: number;
  anyWaitingForRelease?: boolean;
  /** Keys of every item waiting for its target's release (board card). */
  releaseTargetKeys?: string[];
  /** At least one dependency is not yet fulfilled (open or unknown). */
  blocked: boolean;
  /** The card sits on a dependsOn cycle - a configuration error. */
  cycleDetected: boolean;
  /** Closed, deterministic cycle path, e.g. A, B, C, A. */
  cyclePath?: string[];
  /** AGT-2818: at least one edge is a gate that can never open. */
  unsatisfiableGate?: boolean;
}

/**
 * AGT-2818: one way an operator can clear a pickup hold. Mirrors backend
 * `PickupHoldResolution`. AGT-3580: every kind carries a typed `action` that
 * the detail view renders as a button or a link; `detail` stays prose.
 */
export interface PickupHoldResolution {
  /** Machine-readable kind, e.g. `release-target` / `drop-release-gate`. */
  kind: string;
  /** Short imperative label for a button or list row. */
  label: string;
  /** One sentence naming what the operator is deciding. */
  detail: string;
  /** The stable key the resolution acts on, when it has one. */
  targetKey?: string | null;
  /** The stable source key for an edge decision; null means the waiting card. */
  sourceKey?: string | null;
  /** AGT-3580: route, owning project setting, or API action behind this way out. */
  action?: RemedyAction | null;
}

/**
 * AGT-2818: why a card sitting in a pickup lane cannot be picked. Mirrors
 * backend `PickupHoldStatus`, derived from the same facts the runner admission
 * gate consults, so the card and the pickup decision can never disagree. Null
 * on every card that is genuinely pickup-eligible.
 */
export interface PickupHoldStatus {
  expiresAtUtc?: string | null;
  /** Dependency liveness: `satisfiable-soon`, `stalled`, or `unsatisfiable`. */
  classification?: 'satisfiable-soon' | 'stalled' | 'unsatisfiable' | string;
  /**
   * `dependency-gate` | `dispatch-rejection` |
   * `crash-backoff` | `pickup-policy` | `host-capability-missing` | `sign-in-wait` |
   * `runner-project-binding`.
   */
  mechanism: string;
  /** The specific reason, in one operator-facing sentence. */
  reason: string;
  /** When the hold started (ISO 8601 UTC). */
  sinceUtc: string;
  /**
   * Age of the hold at read time. Absent on board cards, which derive the age
   * from `sinceUtc` so an unchanged card keeps the same bytes and ETag.
   */
  heldForSeconds?: number;
  /** True when nothing the system does on its own will ever clear the hold. */
  unsatisfiable: boolean;
  /** The ways out, in the order they should be offered. */
  resolutions: PickupHoldResolution[];
}

/** Server-computed active cards that transitively wait on a human decision. */
export interface TransitiveWaitersStatus {
  keys: string[];
  count: number;
}

/**
 * Response body of `PUT /api/tasks/{id}/references` (AGT-2029). The write now
 * persists even when a referenced key is unknown; those edges come back as
 * `warnings` (the target may be created later) rather than a 400.
 */
export interface SetTaskReferencesResponse {
  references: TaskReferences;
  warnings: { code: string; kind: string; target: string; message: string }[];
}

/**
 * AGT-2069: one follow-up card a planning task spawned (from the AGT-2028 spawn
 * ledger). Mirrors backend `PlanningSpawnRef`. Rendered as a "spawnt: AGT-xxxx"
 * microcard chip on the planning task's detail.
 */
export interface PlanningSpawnRef {
  targetKey?: string | null;
  targetJobId?: string | null;
  targetProject?: string | null;
  reason?: string | null;
  at: string;
}

/**
 * AGT-2069: read-time spawn-visibility + spawn-contract projection for a
 * planning task. Mirrors backend `PlanningSpawnSummary`. Present (non-null) only
 * on `mode === 'planning'` cards; drives the "spawnt: AGT-xxxx" chips, the
 * "no follow-up cards" warning, and the accept-dialog guard against the
 * AGT-1915 trap. `contractSatisfied` is true when a follow-up card exists OR
 * the operator declared "no follow-up intended".
 */
export interface PlanningSpawnSummary {
  spawned: PlanningSpawnRef[];
  spawnedCount: number;
  noFollowUpDeclared: boolean;
  noFollowUpReason?: string | null;
  declaredAt?: string | null;
  contractSatisfied: boolean;
}

/**
 * Concept Dossier projection from the same primary task.dossier link used by
 * the board and the Dossier card list. A deliberate no-Dossier choice is
 * carried separately.
 */
export interface ConceptDossierSummary {
  repoRelativePath?: string | null;
  referenceSource?: string | null;
  noDossierNeeded: boolean;
  noDossierReason?: string | null;
  declaredAt?: string | null;
  /** Task-relative page (`results/...html`) attached when the concept was a small story. */
  attachedPage?: string | null;
  contractSatisfied: boolean;
}

/** A concept card waiting in Human review for its concept review (backend `ConceptReviewMarker`). */
interface ConceptReviewMarker {
  /** The sight-review question; a review with gaps names its findings here. */
  question: string | null;
  since: string | null;
}

/** Informational Token Economy alternative for the task's selected route. */
export interface BetterCandidate {
  model: string;
  thinkingLevel?: string | null;
  benchmarkType: string;
  benchmarkName: string;
  scoreDelta: number | null;
  costDeltaUsd: number | null;
  evidenceAgeDays: number;
  evidenceStale: boolean;
}

/** Cached benchmark query projected onto a Ready task and decision event. */
export interface BetterCandidateNote {
  currentModel: string;
  currentThinkingLevel?: string | null;
  capabilityClass: string;
  evidenceSnapshot: string;
  evaluatedAtUtc: string;
  matrixUrl: string;
  candidates: BetterCandidate[];
}

/** AGT-4727: states of the brief check record on a card. */
export type BriefCheckStatus = 'pending' | 'running' | 'pass' | 'findings' | 'unavailable' | 'released' | 'skipped';

/** One brief check finding: the checklist item, the quoted text and the proposed change. */
export interface BriefCheckFinding {
  item: string;
  quote: string;
  proposal: string;
  reason?: string | null;
  sources?: string[] | null;
  teamMemberInstanceId?: string | null;
}

/** The `briefCheck` record of a card (backend `BriefCheckRecord`). */
export interface BriefCheckRecord {
  status: BriefCheckStatus | string;
  /** Board cards carry the count instead of the findings. */
  findingCount?: number | null;
  hash?: string;
  updatedAt?: string;
  checkedAt?: string | null;
  findings?: BriefCheckFinding[];
  reason?: string | null;
  detail?: string | null;
  cliType?: string | null;
  model?: string | null;
  thinkingLevel?: string | null;
  guideVersion?: string | null;
  inputTokens?: number | null;
  outputTokens?: number | null;
  costUsd?: number | null;
  durationMs?: number | null;
  actor?: string | null;
  actorAction?: string | null;
  actorReason?: string | null;
  actorAt?: string | null;
}

/** AGT-5029: who marked a card to run alone in its project, when and why. Mirrors backend `ExclusiveMark`. */
export interface ExclusiveMark {
  reason: string;
  by: string;
  at: string;
}

/** AGT-5565: who marked a card as a quick change, when and for which target. Mirrors backend `QuickMark`. */
interface QuickMark {
  target: 'beta' | 'master';
  at: string;
  by: string;
}

export interface TaskInfo {
  attentionHolder?: string | null;
  qualityStudioVerdict?: 'pass' | 'concerns' | 'block' | string | null;
  id: string;
  taskKey: string;
  preview?: TaskPreview | null;
  reviewPriority?: 'urgent' | 'normal';
  reviewQueuePosition?: number | null;
  /**
   * AGT-4727: the brief check that ran when the card entered Ready. Board
   * cards carry only `status` and `findingCount`; /details/overview carries
   * the whole record.
   */
  briefCheck?: BriefCheckRecord | null;
  olderBriefDelivery?: {
    attemptId: string;
    briefVersion: string;
    currentBriefVersion: string;
    resultSha?: string | null;
    resultRef?: string | null;
    salvageBranch?: string | null;
    salvageCommitSha?: string | null;
    offeredAtUtc: string;
    status: 'pending' | 'accept' | 'starting-point' | 'discard';
    decidedAtUtc?: string | null;
  } | null;
  /** AGT-3076: set when acceptance needs an override because the run attempt is gone from the authority store. */
  acceptanceAttemptGap?: {
    authorityEpoch: number;
    subjectRunAttemptId: string;
    resultSha: string;
    reason: string;
  } | null;
  key?: string | null;
  displayKey?: string | null;
  title: string;
  summary?: string | null;
  shortVersion?: string | null;
  shortVersionGenerated?: boolean;
  state: string;
  remoteClaimFailure?: {
    attempts: number;
    fingerprint?: string | null;
    reason: string;
    cause?: string | null;
    host?: string | null;
  } | null;
  archiveState?: string | null;
  /** Explicit content approval used only by dependsOn edges with releaseGate=true. */
  released?: boolean;
  order: number;
  agent: string;
  createdAt: string;
  creationSource?: 'human' | 'orchestrator' | 'external' | string;
  createdBy?: string;
  watchPath: string;
  projectName: string;
  folderPath: string;
  lastActivity: string;
  /** UTC instant when the task entered its current lane. */
  enteredLaneAt?: string | null;
  sessionName: string | null;
  /**
   * Per-job orchestrator token rollup. The kanban card renders a small
   * colour-tiered bubble (2.4k / 850k / 3.1M) when this is non-null and
   * the total is greater than zero. List reads contain totals only; task
   * detail carries the per-call rows.
   */
  tokenSummary?: TaskTokenSummary | null;
  model: string | null;
  /** False when model qualification derives the route from task type + policy. */
  modelExplicit?: boolean;
  pinMode?: 'preference' | 'hard';
  thinkingLevel?: string | null;
  /** False when the policy supplies the reasoning level together with the model tier. */
  thinkingLevelExplicit?: boolean;
  /** Informational alternatives from the benchmark matrix. Never changes the route. */
  betterCandidates?: BetterCandidateNote | null;
  cliType: CliType | null;
  quotaFallback?: {
    cliType: string;
    model: string | null;
    reason: string | null;
  } | null;
  waitingForEngineDecision?: boolean;
  /** Intentional, bounded wait for a confirmed nearby CLI quota reset. */
  quotaWait?: {
    cliType: string;
    startedAt: string;
    resetAt: string;
    thresholdMinutes: number;
    reason: string;
    scope?: 'quota' | 'provider' | string;
  } | null;
  /**
   * AGT-W57: the card waits on a cause card opened by the fleet-wide cause
   * breaker. It stays in its lane and shows "Waiting for <key>" instead of
   * being escalated or retried.
   */
  causeWait?: {
    causeKey: string;
    fingerprint: string;
    failureClass: string;
    since: string;
    reason: string;
    /** AGT-3617: the cause in plain words, e.g. "review cannot read the test report". */
    summary?: string | null;
  } | null;
  /**
   * Card kind. `task` is the default. See backend `TaskKinds`.
   */
  kind?: TaskKind;
  /** One primary Dossier; other Dossiers remain ordinary reference links. */
  dossier?: TaskDossier | null;
  /** AGT-5274: the goal this card serves; absent when the card has no goal link. */
  goal?: TaskGoalLink | null;
  /**
   * Execution mode. Mirrors backend `TaskInfo.Mode` (default `coding`).
   * Older payloads may omit it, so callers treat absent as `coding`.
   */
  mode?: TaskMode;
  /**
   * AGT-2795: structured content of a `decision` card. Null / absent on every
   * other kind. Mirrors backend `TaskInfo.Decision`.
   */
  decision?: DecisionContent | null;
  designDecisions?: readonly {
    id: string;
    kind: string;
    question: string;
    choice: string | null;
    blocksAcceptance: boolean;
    message: string;
  }[] | null;
  /** Explicit declaration that this card expects no delivery branch. */
  noBranchExpected?: boolean;
  requiresIntegration?: boolean | null;
  /** Whether the agent may use the web during this task. Mirrors backend `AllowWebAccess`. */
  allowWebAccess?: boolean;
  useOwnSession: boolean | null;
  /**
   * Per-task context-mode override (T1b / ASS-1742): `'clean'` (isolated
   * per-run CLI home) or `'shared'` (the operator's global CLI state). Absent /
   * null means no task override — the run falls back to the project setting and
   * then the platform default (`clean`). Mirrors backend `TaskInfo.ContextMode`.
   */
  contextMode?: string | null;
  lastUsage: SessionUsage | null;
  execution: CliExecution | null;
  commit: TaskCommitInfo | null;
  /**
   * Ordered chain of commits attributed to this task (oldest -> newest).
   * Tasks regularly produce more than one commit across iterations
   * (continue-mode follow-up, crash-recovery + repair, operator-driven
   * steers). Backwards compat: when only the legacy singular `commit`
   * is on disk, the backend surfaces it here as `[commit]`.
   */
  commits?: TaskCommitInfo[];
  /** Board-only short commit label; the full chain is loaded with task detail. */
  commitSummary?: {
    latestShortSha: string;
    latestSubject: string;
    latestFilesChanged: number;
    hasFiles: boolean;
  } | null;
  commitCount?: number;
  /**
   * Board-only branch facts; full provenance is loaded with task detail.
   * `branch` is absent when it is the default `task/{id}` (see `gitContextBranch`).
   */
  gitContext?: { branch?: string; branchTip?: string | null; mergeSha?: string | null } | null;
  /**
   * Cheap "did any run move HEAD / was an auto-commit stamped" signal from
   * the scanner. Lets the card disambiguate a card with zero `commits[]`:
   * `false` -> analysis-only task, render the explicit "no code changes"
   * badge; `true` -> work landed but the attributed chain is still empty,
   * render the "commit discovery pending" diagnostic instead. Never a
   * count - the commit total derives strictly from `commits[]` (SSOT).
   */
  codeActivityDetected?: boolean;
  /** Saved user intent waiting for the auto-pickup loop. Surfaces in the UI as an hourglass badge. */
  pendingIntent?: PendingIntent | null;
  /** Durable question that caused a NeedsInput completion or queued steer. */
  needsInput?: NeedsInputStatus | null;
  /**
   * AGT-2816: read-time projection of the card's `parked-blocker.json` marker.
   * Present only while the card sits in a human-decision lane. It is the
   * AUTHORITATIVE statement about why the card is not moving - a derived
   * escalation headline reads the run's own "Success" and never knew the run
   * had parked itself on a question. Mirrors backend `ParkedBlockerStatus`.
   */
  parkedBlocker?: ParkedBlockerStatus | null;
  /**
   * AGT-5029: the operator mark "run alone in this project". While the card
   * runs no other card of its project starts; it starts only when no other
   * card of its project runs. Null when not marked.
   */
  exclusive?: ExclusiveMark | null;
  /** AGT-5565: the mark of a quick change. Null when the card is not marked. */
  quick?: QuickMark | null;
  /**
   * Auto-mode "stuck loop" snapshot - populated only while the orchestrator is
   * actively answering NEEDS_INPUT for this job. Mirrors backend
   * `AutoLoopSnapshot`. The card shows a "auto-loop N/M" badge so the user
   * can see how much of the budget the orchestrator has spent before the
   * circuit breaker stops it.
   */
  autoLoop?: AutoLoopSnapshot | null;
  /**
   * Live state of the post-completion summary (Haiku) call. Populated only
   * while the summarizer is generating or just finished. The card shows an
   * "auto-reviewing" pill so the user knows the orchestrator is still
   * working on a card that just landed in 4-review.
   */
  summaryState?: TaskSummaryState | null;
  /**
   * Latest categorized runner-outcome issue, derived from logs/cli-output.log.
   * This is read-only observability: it surfaces permission blocks, watchdog
   * timeouts, missing sentinels, and classifier ambiguity without creating a
   * second persistence path beside the existing task log.
   */
  outcomeIssue?: TaskOutcomeIssue | null;
  /**
   * Latest orchestrator-review verdict for this job, sourced from the
   * per-project decision journal. Drives the 4-review kanban swim-lane
   * subdivision (orchestrator-review vs human-review) and the workspace
   * top-banner. Values: `pending`, `reissue`, `escalate`, `accept`. Null
   * when no orchestrator decision exists for this card.
   */
  orchestratorVerdict?: 'pending' | 'reissue' | 'escalate' | 'accept' | null;
  /**
   * Client identity that owns this job. References ClientIdentity.id.
   * Defaults to `local-default` for legacy jobs whose `job.json` predates
   * per-task attribution. The frontend renders a small chip on the card
   * (emoji + colour) so reviewers can see at a glance who is responsible.
   */
  ownerClientId?: string | null;
  /**
   * Optional lifecycle substate. Mirrors backend `TaskInfo.Phase`. Drives
   * the kanban Ready group split (Human Ready vs Intake) and the per-card
   * phase chip. Null means "no explicit phase on disk"; the Ready lane
   * defaults to Human Ready in that case (compatibility contract from
   * docs/concepts/expanded-lifecycle-lanes-plan-2026-05.md).
   *
   * Allowed values for 2-ready: `human-ready`, `intake-running`,
   * `intake-blocked`, `intake-passed`. The 3-progress phase values
   * (`execution-running`, `post-processing-running`, ...) ride on the
   * same field but are owned by the post-processing slice.
   */
  phase?: string | null;
  /** UTC time at which the current lifecycle phase was entered. */
  phaseEnteredAt?: string | null;
  /** Read-only checks projected from lifecycle.json while post-processing runs. */
  postProcessingChecks?: LifecycleCheck[];
  /**
   * Run-Liveness Slice B: when this 3-progress card is waiting on an unanswered
   * steer / NeedsInput question (`phase === 'steer-pending'`), the ISO UTC time
   * the wait started - read from the durable `steer-pending.json` marker. Null
   * otherwise. Drives the card's "Waiting for answer since m:ss" pill so the wait
   * is visible instead of an invisible hang.
   */
  steerPendingSince?: string | null;
  /**
   * Structural classification of the task. One of `bug`, `feature`, or
   * `chore` (default for legacy and technical work). Drives the small chip
   * rendered on the kanban card and the type filter pill in the header.
   * Legacy `user-story` values on disk are normalised to `feature` server-side
   * on read.
   */
  taskType?: string;
  /**
   * Workspace-level tag ids attached to this job. Look up display label /
   * colour in the registry served at GET /api/tags. Unknown ids (entries
   * that were soft-deleted from the registry) render as a faint ghost chip.
   */
  tags?: string[];
  /** Auto-tag outcome. A proposal needs operator review before its tags are attached. */
  taggingStatus?: 'tagged' | 'tags-proposed' | null;
  /**
   * F34 cross-references to other tasks by F33 stable key. Always present
   * (backend surfaces an empty instance when absent on disk). Drives the
   * detail-view reference section and the card `waiting on KEY` badge.
   */
  references?: TaskReferences;
  /** Wiki pages accumulated by completion post-processing. Missing targets are retained as ghosts. */
  relatedWikiPages?: RelatedWikiPage[];
  /**
   * AGT-2029: read-time waits-on status derived from `references.dependsOn`
   * against the whole workspace (all projects, all lanes incl. archive). Mirrors
   * backend `TaskInfo.WaitsOn`. Present (non-null) only on cards that carry
   * dependsOn edges; drives the state-aware, clickable dependency chip on the
   * board card. Null/absent means "no dependencies".
   */
  waitsOn?: WaitsOnStatus | null;
  /**
   * AGT-2795: keys of pending decision cards this card depends on, computed
   * from `dependsOn` on every read. Mirrors backend `TaskInfo.BlockedBy`; the
   * claim guard refuses Ready / In Progress while it is non-empty. Distinct
   * from the declarative `references.blockedBy` edge list.
   */
  blockedBy?: string[];
  /**
   * AGT-2818: why this card cannot be picked while it sits in a pickup lane.
   * Mirrors backend `TaskInfo.PickupHold`; null/absent means the card is
   * genuinely queued and the lane position is honest.
   */
  pickupHold?: PickupHoldStatus | null;
  /** Short reason computed by the server from recorded claim facts. */
  waitingReason?: string | null;
  /** AGT-5405: the reason line for a person who does not know the code; absent when the stored text is already plain. */
  plainReason?: string | null;
  dispatchPlanPosition?: number | null;
  /** Active cards that reach this human-review card through dependsOn edges. */
  transitiveWaiters?: TransitiveWaitersStatus | null;
  /**
   * Append-only commit-provenance record (ASS-1724). Detail-only; board cards
   * receive the bounded `gitContext` derived from these facts.
   */
  provenance?: TaskProvenanceRecord | null;

  /**
   * AGT-2046: compact, always-on merge signal (is the work in develop / main?).
   * Mirrors backend `TaskInfo.MergeSignal`; computed batched + cached per repo
   * on the backend and folded onto the board payload so the card can render a
   * two-segment `[develop|main]` indicator without a per-task graph query. Null
   * on cards with no committed/merged anchor yet.
   */
  mergeSignal?: TaskMergeSignal | null;

  /**
   * AGT-2202: honest, git-derived integration verdict for accepted cards
   * (5-human-review / 6-completed / 7-archive): is the work actually in develop?
   * Mirrors backend `TaskInfo.Integration`; one of integrated / pending /
   * conflict-skipped / no-branch. It also projects the actual delivery ref from
   * card truth, including runner/<host>/<KEY> and evidenced task/<slug> refs.
   * Resolves the "Accept != Merge" blind spot by reading attributed-commit
   * membership at the current target HEAD; lane state and remembered merge
   * attempts cannot force membership. Null on cards not in an accepted lane.
   */
  integration?: TaskIntegrationStatus | null;

  /**
   * Append-only integration bookkeeping rows (backend `TaskInfo.IntegrationRecords`).
   * AGT-3045: an `integrated-*` row proves delivery even when `commits[]` is
   * empty, so the card never reads "no code change" next to it.
   */
  integrationRecords?: TaskIntegrationRecord[] | null;

  /**
   * AGT-2817: the grounds on which this card claims completion - a contained
   * delivery, a named deliverable without code, or an operator override with a
   * written reason. Mirrors backend `TaskInfo.CompletionClaim`. Null on cards
   * that have never been completed and on cards completed before the contract
   * existed; an absent claim is "not recorded", never "no ground".
   */
  completionClaim?: TaskCompletionClaim | null;

  /**
   * AGT-4743: an operator's open request that the Owner archive this card
   * although its delivery is not integrated. Mirrors backend
   * `TaskInfo.ArchiveRequest`; the server drops a request older than the
   * card's current lane entry.
   */
  archiveRequest?: TaskArchiveRequest | null;

  /**
   * PUB-1: read-time "publishable to" signal for accepted (6-completed) cards -
   * which publish targets (npm / NuGet / website) this task's merged work
   * touches, so the card / detail renders a "publishable: npm, website" chip.
   * Computed batched per project on the backend by set-membership of the task's
   * mainline anchor against each target's pending set. Null on non-accepted
   * cards and cards whose work touches no derived publish target.
   */
  publishSignal?: TaskPublishSignal | null;

  /** Commit-derived test-run evidence. Never persisted on the card. */
  testEvidence?: TaskTestRunEvidence | null;

  /**
   * AGT-2717: canonical, read-time merge of every review attempt across both
   * planes (local `code-review-grade-*.md` and remote
   * `remote-review-grade-*.md`). The escalation banner, Evidence tab, Result
   * header, and board chip all render off this single projection instead of
   * each parsing their own subset of review artifacts. Never persisted.
   */
  reviewProjection?: ReviewProjectionView | null;
  /**
   * AGT-3845: the current Remote Review attempt is settled but its grade
   * report is not written yet, so `reviewProjection` does not carry it yet.
   */
  reviewEvidencePending?: boolean;

  /**
   * ASS-1751: read-time run-activity classification for `3-progress` cards,
   * distinguishing a live run, a failed run waiting out the rapid-crash
   * backoff, and an orphan killed by a backend restart. Present only on
   * Progress-lane tasks; null/absent on every other lane. Pure visibility.
   */
  runActivity?: TaskRunActivity | null;

  /**
   * Current-attempt pipeline liveness projected from existing run/step events
   * and queue membership. Previous attempts are never included.
   */
  liveStatus?: TaskLiveStatus | null;

  /**
   * Set when the task was completed out-of-band (operator chat, external
   * agent, remote host) and reconciled through
   * `POST /api/tasks/{id}/external-completion` instead of a runner run.
   * Mirrors backend `TaskInfo.ExternalCompletion`; null on every task that
   * finished through the normal runner/review path. Drives the
   * "extern erledigt" badge on the card. See
   * docs/concepts/out-of-band-task-completion.md §3.
   */
  externalCompletion?: ExternalCompletionInfo | null;

  /**
   * AGT-2003: runner holding this task's active run lease, folded on by the
   * read overlay only while the task is `3-progress` and a lease is held; null
   * otherwise. Mirrors backend `TaskInfo.Runner`. A remote runner acquires the
   * run lease before it spawns its CLI (a local in-process run holds none), so
   * a non-null value with `isRemote` is the signal the board card uses to show
   * "→ <runner>" next to the CLI badge instead of the quiet local presentation.
   */
  runner?: TaskRunnerInfo | null;

  /** Canonical runtime-backed execution owner, health, and routing context. */
  executionLocation?: TaskExecutionLocation | null;

  /**
   * AGT-2069: read-time spawn-visibility + spawn-contract projection, present
   * (non-null) only on planning-mode cards. Mirrors backend
   * `TaskInfo.PlanningSpawn`. Drives the spawn chips / "no follow-up cards"
   * warning on the planning task's detail and the accept-dialog guard against
   * the AGT-1915 trap. Null on every coding or research card.
   */
  planningSpawn?: PlanningSpawnSummary | null;
  /** Concept dossier link or deliberate no-dossier decision. Null outside concept mode. */
  conceptDossier?: ConceptDossierSummary | null;
  /**
   * AGT-5018 (owner decision E3): set on a concept card in Human review that waits
   * for its concept review. Null in every other lane and mode.
   */
  conceptReview?: ConceptReviewMarker | null;
}

export interface TaskPreview {
  address: string;
  status: 'queued' | 'updating' | 'deploying' | 'ready' | 'failed' | 'removing';
  deliverySha: string;
  screenshotUrl?: string | null;
  updatedAtUtc: string;
  expiresAtUtc: string;
  jobId?: string | null;
}

export interface LifecycleCheck {
  name: string;
  status: 'pending' | 'running' | 'passed' | 'failed' | 'skipped' | string;
  startedAt?: string | null;
  finishedAt?: string | null;
  detail?: string | null;
}

/**
 * Card-renderable projection of the runner that holds a task's active run lease
 * (AGT-2003). Mirrors backend `TaskRunnerInfo`. Sourced from the in-memory
 * run-lease record; `runnerName` + `isRemote` drive the badge, the lease id /
 * fencing token ride along for the tooltip.
 */
export interface TaskRunnerInfo {
  runnerId: string;
  /** Human-facing runner name shown on the badge (e.g. `agent-runner-01`). */
  runnerName: string;
  hostname: string;
  backendName: string;
  /** True when the lease owner is a different runner than this backend — a remote host. */
  isRemote: boolean;
  leaseId: string;
  fencingToken: number;
  /** UTC ISO instant the active lease was acquired. */
  acquiredAt: string;
}

// (TaskExecutionState, RemoteDispatchRejection, TaskExecutionLocation now in domain/tasks/task-primitives.ts; re-exported above)

/**
 * Provenance of an out-of-band task completion. Mirrors backend
 * `ExternalCompletionInfo`; the canonical narrative lives in
 * `results/deliverables.md` and the `external_completion` timeline event, this
 * is the small card-renderable summary behind the "extern erledigt" badge.
 */
export interface ExternalCompletionInfo {
  /** Who / which channel completed the task (operator name, agent id, "chat", ...). */
  source: string;
  /** One-line result summary shown in the badge tooltip; may be empty. */
  summary?: string | null;
  /** UTC instant the external completion was recorded (ISO 8601). */
  completedAt: string;
}

export interface TaskOutcomeIssue {
  kind:
    | 'permission-blocked'
    | 'watchdog-timeout'
    | 'tool-router-error'
    | 'no-reply'
    | 'missing-terminal-sentinel'
    | 'classifier-unknown'
    | 'heuristic-done'
    | 'environment-blocker'
    | string;
  label: string;
  severity: 'Info' | 'Warn' | 'High' | string;
  /** Bounded compatibility text for compact consumers. */
  summary: string;
  /** Complete normalized source line, rendered only inside technical details. */
  technicalDetails?: string | null;
  lastSeenAt: string | null;
}

/**
 * AGT-5478: a host gets no new coding work because the environment preparation
 * of several cards failed there. Mirrors the backend `HostCodingPause` record.
 */
export interface HostCodingPause {
  host: string;
  /** `awaits-card`: the time is over and the next claim gets one card; `tests-card`: that card is preparing. */
  state: 'paused' | 'awaits-card' | 'tests-card';
  /** Why the host is paused, in one sentence. */
  reason: string;
  startedAt: string;
  endsAt: string;
  durationMinutes: number;
  cards: readonly { taskKey: string; failedAt: string; reason: string }[];
  testCard?: string | null;
}

/**
 * One entry returned by GET /api/clients. Keep in sync with the backend
 * `ClientSummary` record.
 */
export interface ClientSummary {
  id: string;
  displayName: string;
  emoji: string | null;
  colour: string | null;
  kind: 'human' | 'agent-instance' | 'external-tool' | 'service' | 'retired';
  registeredAt: string;
  lastSeenAt: string | null;
  tokenBudgetMonthly: number | null;
  notes: string | null;
  defaultCliType?: string | null;
  defaultModel?: string | null;
  defaultThinkingLevel?: string | null;
  runnerGitStatus?: 'ready' | 'ready-no-workflow-scope' | 'read-only' | null;
  runnerGitDetail?: string | null;
  runnerGitCheckedAt?: string | null;
  runnerProjectPreflights?: RunnerProjectPreflight[];
  drainRequestedAt?: string | null;
  /** AGT-5478: the pause after failed environment preparations of several cards. */
  codingPause?: HostCodingPause | null;
  retireRequestedAt?: string | null;
  runnerDaemonState?: 'running' | 'read-only' | 'stopped' | null;
  runnerLastClaimAt?: string | null;
  runnerActiveSlots?: number | null;
  runnerAvailableSlots?: number | null;
  /** Central host capacity targets (AGT-2302 / AGT-2376). */
  runnerDesiredMaxParallelism?: number | null;
  runnerTargetLoadPercent?: number | null;
  runnerRampStrategy?: 'conservative' | 'balanced' | 'aggressive' | null;
  runnerCapacityUpdatedAt?: string | null;
  /** Ceiling the live daemon reports as adopted. Telemetry, not policy. */
  runnerEffectiveMaxParallelism?: number | null;
  runnerEffectiveMaxParallelismAppliedAt?: string | null;
  /** Present only for a synthetic row representing an unreadable identity file. */
  identityFileError?: string | null;
  identityFileName?: string | null;
  identityFileModifiedAt?: string | null;
  identityFileSizeBytes?: number | null;
  identityRestoreHint?: string | null;
}

export interface RunnerProjectPreflight {
  projectId: string;
  projectName: string;
  registrationFingerprint: string;
  repositoryUrl: string;
  fetchUrl: string;
  pushUrl: string;
  targetBranch?: string;
  status: 'ready' | 'failed';
  detail: string;
  checkedAt: string;
}

/**
 * Body returned by GET/PUT /api/clients/{id}/defaults. Keep in sync with the
 * backend `ClientDefaultsResponse` record.
 */
export interface ClientDefaultsResponse {
  id: string;
  defaultCliType: string | null;
  defaultModel: string | null;
  defaultThinkingLevel: string | null;
}

/**
 * Per-job orchestrator token rollup. Mirrors backend `TaskTokenSummary`.
 * Surfaced on the kanban card as a colour-tiered "token bubble" with a
 * hover popover that lists per-call rows.
 */
// (TaskTokenSummary, TaskTokenCall now in domain/tokens/task-token-summary.model.ts)

export interface AutoLoopSnapshot {
  iteration: number;
  maxIterations: number;
  tokensUsed: number;
  maxTokens: number;
  startedAt: string;
  lastAt: string;
  lastQuestion?: string | null;
  lastReply?: string | null;
  lastError?: string | null;
}

// (TaskCommitInfo, TaskCommitDetail now in features/git/models/git.model.ts; re-exported above)

export interface SessionUsage {
  at: string;
  tokens: string | null;
  changes: string | null;
  requests: string | null;
}

// (CliModelInfo, CliModelCatalog, CopilotModelInfo, CopilotModelCatalog,
// CliSessionInfo, CliUsageProjectGroup, CliUsageSection, CliUsageReport
// now in features/cli/models/cli.model.ts; re-exported below.)

export type TaskSummaryStatus = 'none' | 'generating' | 'ready' | 'failed' | 'degraded';

/**
 * How a follow-up sent through the chat box should be interpreted by the
 * runner. Mirrors backend ContinueModes.
 *
 * - continue: next conversation turn, default.
 * - steer:    course correction; the agent overrides its current plan.
 * - extend:   additive extension; backend writes prompt-N.md and the agent
 *             treats the original task plus the new prompt as the full job.
 * - newTask:  new sub-task in the same session; prior context preserved but
 *             the request is new.
 */
export type ContinueMode = 'continue' | 'steer' | 'extend' | 'newTask';

/**
 * Saved user intent waiting for the auto-pickup loop to run. Populated when
 * the user sends a follow-up to a job that is not the project's current
 * active job; the project busy at the time saved this draft on disk.
 * Mirrors backend `PendingIntent`.
 */
export interface PendingIntent {
  version?: number;
  mode: ContinueMode;
  /** On a board card only the first 200 characters; /details/overview has all. */
  prompt: string;
  /** Board card: the prompt was cut to its first 200 characters. */
  promptTruncated?: boolean;
  savedAt: string;
  savedReason?: string;
  author?: string | null;
  savedAgainstActiveJobId?: string | null;
}

/**
 * Discriminated response for `POST /api/tasks/{id}/continue` and `/start`.
 * `started` means the run is live; `queued` means the user's intent has
 * been saved on the target task and it is now in `2-ready`. The frontend treats
 * `queued` as success-with-info (no modal); the chat carries the
 * orchestrator's `[queued]` line. `saved` means the intent persisted but
 * the move to Ready failed, so the operator must move the card.
 */
export interface ContinueTaskResponse {
  status: 'started' | 'queued' | 'saved';
  execution?: CliExecution | null;
  queued?: ContinueTaskQueuedInfo | null;
  /** AGT-3483: the result ref a queued round starts from; absent when it keeps today's checkout. */
  base?: ContinueRoundBase | null;
}

/**
 * Mirrors backend `ContinueRoundBaseInfo` (AGT-3483). `source` is
 * `latest-result`, `explicit`, `review-fix-round` or `existing`.
 */
export interface ContinueRoundBase {
  ref: string;
  sha: string;
  source: string;
  resultAttemptId?: string | null;
}

/** `GET /api/tasks/{id}/failure/continue` (AGT-3582): the failure continuation guard, read only. */
export interface FailureContinuationCheck {
  available: boolean;
  reason: string | null;
  isolationActive?: boolean;
}

export interface ContinueTaskQueuedInfo {
  reason: string;
  activeJobId?: string | null;
  activeJobTitle?: string | null;
  position: number;
  promotedFromState?: string | null;
}

/**
 * One entry in the orchestrator log feed for a project. Mirrors backend
 * `OrchestratorLogEntry`. Kinds: decision / action / observation /
 * intervention. Topics group entries in the UI feed.
 */
// (OrchestratorLogEntry/TokenUsage/Response now in features/orchestrator/models; re-exported below)

/**
 * Per-project rollup of orchestrator token amounts plus a theoretical
 * API-cost estimate. Mirrors backend `TokenSummary`. Three independent
 * dimensions are surfaced separately by the UI: amounts (real),
 * theoretical API cost (estimate, must carry the disclaimer), and
 * subscription quota (linked from `/api/cli/quota`, not folded here).
 */
// (Token rollups + ad-hoc usage + timeline now in features/tokens/models/tokens.model.ts; re-exported below)

// (ProjectTokenCategory, ProjectTokenUsageSummary, ProjectTokenHeatmapCell,
// ProjectTokenHeatmapJob, ProjectTokenHeatmap, ProjectExpensiveJob,
// ProjectExpensiveJobsResponse, ProjectJobTokenRun, ProjectJobTokenDetail
// now in features/project-token-usage/models; re-exported below.)

/**
 * Mirrors backend `TaskScreenshot`. One screenshot file produced during
 * a job's runs and harvested into `<job>/results/`. The strip in the
 * protocol pane and the workspace visual evidence reel both render
 * arrays of these.
 */
// (TaskScreenshot + TaskScreenshotsResponse + WorkspaceScreenshotsResponse now in features/screenshots/models; re-exported below)

/**
 * Long-lived orchestrator session record. The orchestrator boots one of
 * these per project at app start; subsequent decisions resume the same
 * Claude session via `-r <sessionId>`, so the orchestrator carries
 * project context and prior decisions in its conversation memory.
 * Mirrors backend `OrchestratorSession`.
 */
// (Orchestrator session + chat now in features/orchestrator/models; re-exported below)

// Project chat now renders through the `coding-agent-chat` Composer host in
// features/orchestrator. The former app-local Slice D models/components were
// retired with MC-0a.

// (TokenSummaryByModel now in features/tokens/models/tokens.model.ts; re-exported below)

/** Outcome classes of the closing Result assessment (AGT-3046). */
export type SummaryOutcome =
  | 'delivered'
  | 'delivered-via-operator-merge'
  | 'parked-on-decision'
  | 'failed'
  | 'no-op';

/** Two card signals that cannot both be read at face value. */
export interface SummaryInconsistency {
  kind: string;
  signalA: string;
  signalB: string;
  explanation: string;
  workMayBeLost: boolean;
}

/**
 * `summary-assessment.json`, written next to status.md by the
 * `post-summary-assessment` step and served with the status document.
 */
export interface SummaryAssessment {
  version: number;
  outcome: SummaryOutcome;
  outcomeReason: string | null;
  policyOutcome: SummaryOutcome;
  source: 'model' | 'policy';
  fallbackReason: string | null;
  model: string | null;
  generatedAt: string;
  inconsistencies: SummaryInconsistency[];
}

export interface TaskSummaryState {
  status: TaskSummaryStatus;
  startedAt: string | null;
  finishedAt: string | null;
  errorMessage: string | null;
  bytesWritten: number | null;
  attempt?: number | null;
  maxAttempts?: number | null;
}

/**
 * One entry in the prompt-extension timeline. Backend writes prompt-1.md,
 * prompt-2.md, ... when the user sends a follow-up in Extend mode. The
 * Task Description pane renders these as a blog-style sequence below the
 * original task body.
 */
export interface TaskPromptHistoryEntry {
  index: number;
  fileName: string;
  markdown: string;
  writtenAt: string;
}

/**
 * One entry in the task's title-revision timeline, stored in
 * `title-history.json` in the job folder. Appended by the rename
 * endpoint whenever the title actually changes. Oldest first.
 */
export interface TaskTitleHistoryEntry {
  at: string;
  oldTitle: string;
  newTitle: string;
  source: string;
}

export type PromptEnrichmentStatus = 'enriched' | 'unchanged' | 'fallback-unenriched' | 'blocked';

export interface PromptEnrichmentCandidate {
  id: string;
  title: string;
  source: string;
  signals: string[];
  decision: 'appended' | 'rejected-budget' | 'rejected-project-disabled' | string;
  reason: string;
  missingPath?: string | null;
  estimatedTokens: number;
}

export interface PromptEnrichmentBlock {
  id: string;
  title: string;
  source: string;
  project?: string;
  repository?: string;
  sourceVerification?: 'repository' | 'pipeline-explicit' | string;
  revision: string;
  digestSha256: string;
  tier: string;
  order: number;
  estimatedTokens: number;
  exactContent: string;
}

export interface PromptEnrichmentReport {
  schemaVersion: string;
  enrichmentId: string;
  generatedAtUtc: string;
  status: PromptEnrichmentStatus;
  originalPromptSha256: string;
  enrichedPromptSha256: string;
  policy: {
    id: string;
    version: string;
    projectEnabled: boolean;
    selector: string;
    tokenizer: string;
    tokenBudget: number;
    optionalBlockLimit: number;
    ruleCharacterLimit?: number | null;
    styleGuideSnapshotId?: string | null;
  };
  detectedAreas: string[];
  candidates: PromptEnrichmentCandidate[];
  appendedBlocks: PromptEnrichmentBlock[];
  ruleBlocks?: {
    id: string;
    version?: string | null;
    source: 'platform-default' | 'project';
    sourcePath: string;
    digestSha256?: string | null;
    decision: 'included' | 'skipped';
    reason: string;
  }[];
  ruleWarnings?: { code: string; sourcePath: string; message: string }[];
  tokens: {
    tokenizer: string;
    original: number;
    appended: number;
    final: number;
    preprocessingInput: number;
    preprocessingOutput: number;
    preprocessingCacheRead: number;
    preprocessingCacheCreation: number;
  };
  cost: {
    currency: string;
    selectorUsd: number;
    appendedInputUsd?: number | null;
    estimateModel?: string | null;
    unknownReason?: string | null;
  };
  timingMs: number;
  warnings: string[];
  errors: string[];
}

export interface TaskDetail {
  info: TaskInfo;
  promptMarkdown: string | null;
  enrichmentReport?: PromptEnrichmentReport | null;
  promptHistory: TaskPromptHistoryEntry[];
  titleHistory: TaskTitleHistoryEntry[];
  statusMarkdown: string | null;
  statusGeneration?: FileGenerationMeta | null;
  contextUsage: ContextUsageSnapshot | null;
  log: TaskLogEntry[];
  summaryState: TaskSummaryState | null;
  /** Closing Result assessment for the current status.md; absent before one ran. */
  summaryAssessment?: SummaryAssessment | null;
  /**
   * Task-level review evidence. Populated from
   * `<job>/results/review-evidence.jsonl`. Findings produced by security
   * audits, code-review passes, task checks, or human notes. Empty when
   * the file is absent. Findings are evidence for review, not blockers:
   * the lane transitions never gate on them. See
   * `docs/system/contracts/filesystem.md` "results/review-evidence.jsonl".
   */
  reviewEvidence: ReviewEvidenceEntry[];
}

export interface QualityChangeFinding {
  fingerprint: string;
  ruleId: string;
  severity: 'critical' | 'high' | 'medium' | 'low' | 'info';
  path: string;
  line: number;
  message: string;
}

export interface QualityChangeDocument {
  verdict: 'pass' | 'concerns' | 'block' | 'provider-unavailable' | 'timeout' | 'auth-failure' | 'unparseable';
  ruleSetHash: string;
  findings: QualityChangeFinding[];
}

export interface QualityChangeRound {
  round: number;
  attemptId: string;
  runAttemptId: string;
  repositoryId: string | null;
  baseSha: string;
  headSha: string;
  commitCount: number;
  mode: 'off' | 'shadow' | 'decide';
  reviewedAtUtc: string;
  document: QualityChangeDocument | null;
  unavailableReason: string | null;
}

export interface QualityChangeView {
  state: 'not-registered' | 'waiting' | 'reviewing' | 'pass' | 'concerns' | 'block' | 'unavailable' | 'shadow' | 'outdated' | 'not-reviewed';
  repositoryId: string | null;
  currentHead: string | null;
  rounds: QualityChangeRound[];
  landedSha: string | null;
  landedBaseSha: string | null;
  landedPatchEqualsReviewedPatch: boolean | null;
}

export interface ResultHistoryEntry {
  id: string;
  timestamp: string;
  producer: string;
  producerKind: 'run-attempt' | 'review-attempt' | 'external-completion' | 'scaffold' | string;
  lane: string;
  result: string;
  case: string;
  source: 'task-folder' | 'workspace-history' | string;
  version: number | null;
}

export interface ResultHistoryDocument {
  entry: ResultHistoryEntry;
  markdown: string;
}

/**
 * `X-Result-History-Legacy`: whether the background backfill of a card's
 * pre-snapshot Results from workspace git has an answer yet (AGT-3086).
 */
export type ResultHistoryLegacyState = 'pending' | 'complete' | 'failed';

export interface ResultHistoryList {
  entries: ResultHistoryEntry[];
  legacy: ResultHistoryLegacyState;
}

export type ReviewEvidenceSource = 'security-audit' | 'code-review' | 'task-check' | 'human-note' | 'other';
export type ReviewEvidenceSeverity = 'info' | 'warn' | 'high';

export interface ReviewEvidenceEntry {
  id: string;
  source: ReviewEvidenceSource;
  severity: ReviewEvidenceSeverity;
  title: string;
  ruleId?: string | null;
  body: string | null;
  createdAt: string;
  runIndex: number | null;
  artifacts: string[];
  fileRefs: string[];
  acknowledged: boolean;
  followupJobId: string | null;
  gapObligation?: object | null;
  sourceTaskKey?: string | null;
}

export interface ContextUsageSnapshot {
  at: string;
  command: string;
  status: string;
  error: string | null;
  metrics: ContextUsageMetric[];
  sections: ContextUsageSection[];
  notes: string[];
  rawText: string;
}

// (ContextUsageMetric now in domain/tasks/task-primitives.ts)

export interface ContextUsageSection {
  title: string;
  items: string[];
}

export interface TaskLogEntry {
  timestamp: string;
  event: string;
  detail: string | null;
}

/**
 * Kind classification used by the Files tab (F48). Mirrors
 * `TaskArtifactKind` on the backend; values arrive as camel-case strings
 * because of `JsonStringEnumConverter(JsonNamingPolicy.CamelCase)`.
 */
export type TaskArtifactKind = 'prompt' | 'aspect' | 'codeReview' | 'note' | 'other';

export interface FileGenerationMeta {
  file: string;
  kind: string;
  model?: string | null;
  cli?: string | null;
  tokensIn: number;
  tokensOut: number;
  cacheReadTokens?: number;
  cacheCreationTokens?: number;
  tokensTotal: number;
  startedAt?: string | null;
  endedAt?: string | null;
  durationMs: number;
  runIndex?: number | null;
  stepId?: string | null;
  headShaAfter?: string | null;
}

/**
 * One supported document in the job root surfaced by the Files tab. Markdown,
 * HTML, and structured aspect JSON are listed. The content
 * itself is not embedded — the Files tab fetches it lazily through
 * `GET /api/tasks/{id}/files/{fileName}` lazily for the Files-tab surface.
 */
export interface TaskArtifact {
  name: string;
  sizeBytes: number;
  mtime: string;
  kind: TaskArtifactKind;
  /** Set when `kind === 'aspect'`; e.g. `code-quality` for `aspect-code-quality.md`. */
  aspectName?: string | null;
  generation?: FileGenerationMeta | null;
}

export interface TaskArtifactsResponse {
  jobId: string;
  files: TaskArtifact[];
}

export type TaskFileSourceScope = 'auto' | 'workspace' | 'code';

export interface TaskFileVersionProvenance {
  source: TaskFileSourceScope | string;
  path: string;
  steps?: string | null;
  generation?: FileGenerationMeta | null;
}

export interface TaskFileHistoryEntry {
  sha: string;
  at?: string | null;
  runIndex?: number | null;
  verdict?: string | null;
  message: string;
  author: string;
  provenance: TaskFileVersionProvenance;
}

export interface GroupedJobs {
  /** Triage staging area; default landing for new jobs, never auto-picked. */
  backlog: TaskInfo[];
  preparation: TaskInfo[];
  /**
   * Retired 1a-orchestrator-prep lane. Orchestrator prep now runs in-place on
   * 1-preparation as the optional `pre-orchestrator-prep` pipeline step (see
   * PipelineCatalogue); the board no longer renders this lane. The field stays
   * so the frontend keeps parsing the grouped payload (same retired-lane
   * pattern as `failedPickup`), and the backend boot-migrates any stray 1a
   * cards back to 1-preparation. Always empty after a clean boot.
   */
  orchestratorPrep: TaskInfo[];
  ready: TaskInfo[];
  progress: TaskInfo[];
  /**
   * ADR-0051 drain-era plumbing: the retired 3a-failed-pickup lane. No live
   * path populates it and the board no longer renders it; the field stays so
   * the frontend keeps parsing the grouped payload while the backend boot
   * drain empties any historical folders. Always empty after a clean boot.
   */
  failedPickup: TaskInfo[];
  /**
   * Park lane for tasks that exhausted their auto-pickup retry budget without
   * reaching review (3b-code-not-complete). Hide-when-empty. The runner moves
   * an offender here and keeps auto-mode running; the project only flips to
   * manual once the systemic "3x3" pattern trips.
   */
  codeNotComplete: TaskInfo[];
  /** ADR-0025 lane: orchestrator's review pass (4-auto-review). */
  autoReview: TaskInfo[];
  /** Acceptance lane for finished deliveries backed by evidence (5-human-review). */
  humanReview: TaskInfo[];
  /** Decision lane: true escalations that need operator input (5e-escalated). */
  escalated: TaskInfo[];
  /** Legacy alias for pre-ADR-0025 clients; equal to `autoReview`. */
  review: TaskInfo[];
  completed: TaskInfo[];
  archive: TaskInfo[];
}

/**
 * AGT-2726 — wire shape of `GET /api/tasks/grouped`: the lanes plus the
 * background Git-index freshness stamp folded into every card's merge/
 * integration/publish/test-run signal. `gitStateAt` is the oldest index
 * timestamp among the repositories represented on the board; `stale` is true
 * while at least one of them has never been indexed yet or is mid-refresh.
 * Kept separate from {@link GroupedJobs} so `Object.values(grouped)` (used to
 * flatten every lane into one job list) never has to skip non-array fields.
 */
// ADR-0025: state strings use the new seven-lane order.
// ADR-0026: 1a-orchestrator-prep joins the catalog. The 1b-needs-human-review
// bounce lane has been retired (its "Human decision needed" concept was
// obsoleted; the backend boot-migrates stray 1b folders to 2-ready).
// ADR-0051 drain-era plumbing: 3a-failed-pickup is retired (no live path
// populates it, board no longer renders it). The mapping stays so a
// historical folder still parses into its group while the boot drain empties
// the lane.
export const STATE_TO_LANE: Readonly<Record<string, keyof GroupedJobs>> = {
  [TaskState.Backlog]: 'backlog',
  [TaskState.Preparation]: 'preparation',
  [TaskState.OrchestratorPrep]: 'orchestratorPrep',
  [TaskState.Ready]: 'ready',
  [TaskState.Progress]: 'progress',
  [TaskState.FailedPickup]: 'failedPickup',
  [TaskState.CodeNotComplete]: 'codeNotComplete',
  [TaskState.AutoReview]: 'autoReview',
  [TaskState.HumanReview]: 'humanReview',
  [TaskState.Escalated]: 'escalated',
  [TaskState.Completed]: 'completed',
  [TaskState.Archive]: 'archive',
};

export interface BoardCardReference {
  projectName: string;
  key: string;
  enteredLaneAt: string;
  phase?: string;
}

export const BOARD_INITIAL_LIMIT = 20;
export const BOARD_PAGE_SIZE = 50;
export const BOARD_OPEN_LANE_THRESHOLD = 100;

export function boardCardReferenceKey(card: BoardCardReference): string {
  return `${card.projectName}::${card.key}`;
}

export interface GroupedJobsResponse extends GroupedJobs {
  laneTotals?: Partial<Record<keyof GroupedJobs, number>>;
  laneReferences?: Partial<Record<keyof GroupedJobs, BoardCardReference[]>>;
  gitStateAt: string | null;
  stale: boolean;
}

/**
 * ASS-1727 — one row in the paged Archive read endpoint
 * (`GET /api/tasks/archive`). The board `grouped.archive` lane is
 * intentionally empty (the cache-backed board scan excludes the terminal
 * lane), so the Archive view hydrates from this slim projection instead of
 * the full `TaskInfo`. Mirrors backend `ArchivedTaskInfo`.
 */
export interface ArchivedTaskInfo {
  id: string;
  taskKey: string;
  key?: string | null;
  title: string;
  state: string;
  projectName: string;
  watchPath: string;
  enteredLaneAt: string;
  lastActivity: string;
  commitCount: number;
  codeActivityDetected: boolean;
  taskType: string;
  cliType?: string | null;
  agent: string;
  archiveState?: string | null;
}

/**
 * ASS-1727 — paged envelope for `GET /api/tasks/archive`. `total` is the
 * full unpaged count (drives "load more" / empty-state); `items` is the
 * newest-first slice for the requested `offset`/`limit`. Mirrors backend
 * `ArchivedTasksResponse`.
 */
export interface ArchivedTasksResponse {
  items: ArchivedTaskInfo[];
  total: number;
  offset: number;
  limit: number;
}

export const TASK_SUMMARY_MAX_LENGTH = 1000;

export interface CreateTaskRequest {
  id?: string;
  title: string;
  summary?: string;
  shortVersion?: string;
  order?: number;
  agent: string;
  watchPath: string;
  promptMarkdown?: string;
  targetState?: string;
  cliType?: CliType;
  model?: string;
  thinkingLevel?: string;
  modelExplicit?: boolean;
  thinkingLevelExplicit?: boolean;
  /** One of `bug`, `feature`, `chore`. Defaults to `chore` server-side. */
  taskType?: string;
  /** Workspace tag ids to attach on create. */
  tags?: string[];
  /** Card kind: `task` (default) or `decision`. */
  kind?: TaskKind;
  /** Execution mode. Defaults to `coding` server-side. */
  mode?: TaskMode;
  /** Explicitly declare that this task expects no delivery branch. */
  noBranchExpected?: boolean;
  requiresIntegration?: boolean | null;
  /** Web access. When omitted, defaults by mode (research = on, else off). */
  allowWebAccess?: boolean;
  /** Ownership-routing input. The backend resolves and validates the destination. */
  routing?: ComponentRoutingRequest;
  requestedTaskPrefix?: string;
  dossier?: { path: string; section?: string | null; decision?: string | null; implementationIndex?: number | null };
}

/**
 * Payload from GET /api/tasks/{id}/promote-to-coding: a pre-filled coding-task
 * draft derived from a finished planning task. The frontend seeds the existing
 * create-task modal with these fields and re-uploads `attachments` byte-for-byte
 * into the new task. See docs/concepts/planning-research-task-kinds-2026-05.md.
 */
export interface PromoteToCodingResponse {
  title: string;
  summary?: string | null;
  promptMarkdown: string;
  mode: TaskMode;
  targetState: string;
  watchPath: string;
  projectName: string;
  attachments: PromoteAttachmentRef[];
}

/** One copyable image attachment from a promoted planning task. */
export interface PromoteAttachmentRef {
  fileName: string;
  /** Source folder on the planning task: `results` or `attachments`. */
  source: string;
  /** Relative API URL serving the image bytes. */
  url: string;
}

/** The one Dossier that owns a card, and the card's slice position in it. */
/** Direct goal link of a card (AGT-5274): goal key and optional milestone id such as `M2`. */
export interface TaskGoalLink {
  key: string;
  milestone?: string | null;
}

export interface TaskDossier {
  path: string;
  section?: string | null;
  decision?: string | null;
  /** Zero-based slice index in the Dossier's `implementationTasks`. */
  implementationIndex?: number | null;
  /** Slices the Dossier proposed when the card was cut. */
  implementationCount?: number | null;
}

/** One implementation slice proposed by a concept Dossier, in Dossier order. */
export interface ConceptImplementationTask {
  /** Slice id, unique within the Dossier descriptor. */
  id?: string | null;
  title: string;
  promptMarkdown: string;
  /** Ids of earlier slices that must be delivered first. */
  dependsOn?: string[];
  section?: string | null;
  decisionId?: string | null;
  environments?: string[];
  /** A slice that carries its own fork becomes a decision card instead of a coding card. */
  decision?: DecisionContent | null;
}

/** The working decision a promoted card implements: the operator's pick, else the recommendation. */
export interface ConceptDecisionAssumption {
  id: string;
  label: string;
  optionId: string;
  optionLabel: string;
  operatorSelected: boolean;
  isWorkingAssumption: boolean;
}

export interface ConceptSourceDocument {
  repoRelativePath: string;
  title: string;
  decisions?: ConceptDecisionAssumption[];
}

/** Validated implementation-card proposals from a published concept Dossier. */
export interface PromoteConceptResponse {
  source: ConceptSourceDocument;
  items: ConceptImplementationTask[];
  mode: TaskMode;
  targetState: string;
  watchPath: string;
  projectName: string;
  /** Effective route used by each new implementation card. */
  route?: { cliType: string; model: string | null; thinkingLevel: string | null } | null;
  /** Slices that already have a card from an earlier promotion. */
  promoted?: PromotedConceptTask[];
  recovery?: ConceptPromotionRecovery | null;
}

export interface ConceptPromotionRecovery {
  phase: string;
  created: PromotedConceptTask[];
  nextAction: string;
}

export interface PromotedConceptTask {
  jobId: string;
  taskKey?: string | null;
  title: string;
  itemIndex?: number | null;
  state?: string | null;
}

export interface PromoteConceptTasksResponse {
  source: ConceptSourceDocument;
  created: PromotedConceptTask[];
}

/**
 * Workspace-level tag registry entry served by GET /api/tags. Drives the
 * label + colour for tag chips on cards and in the filter bar.
 */
export interface TagRegistryEntry {
  id: string;
  label: string;
  color: string;
  description: string;
  /**
   * 'area' or 'facet' (AGT-2803). An area tag names the bounded part of the
   * application an item belongs to and owns a glossary; a facet tag names a
   * cross-cutting aspect. Optional so a client built against an older backend
   * keeps deserializing.
   */
  kind?: 'area' | 'facet';
}

export interface TaskOrderItem {
  jobId: string;
  watchPath: string;
}

export interface WatchPathEntry {
  name: string;
  path: string;
  rootPath: string;
}

/** Mirrors backend `ProjectUrlStartRule`: how to build/start a URL's server. */
export interface ProjectUrlStartRule {
  command: string;
  cwd: string | null;
  port: number | null;
  healthUrl?: string | null;
  /** Console-silence window. Existing persisted values retain this field. */
  readinessTimeoutSeconds?: number;
  /** Absolute startup ceiling even while console output remains active. */
  startupTimeoutSeconds?: number;
  /** `manual` | `package-json` | `readme`. */
  source: string;
}

/** Snapshot of a backend-owned dev-server process for a project URL. */
export interface ProjectUrlProcessSnapshot {
  started: boolean;
  projectId: string;
  urlId: string;
  command: string;
  cwd: string;
  state: 'starting' | 'running' | 'exited' | 'stopped' | 'failed';
  processId: number | null;
  startedAtUtc: string;
  finishedAtUtc: string | null;
  exitCode: number | null;
  output: string[];
}

/** Mirrors backend `ProjectUrlRecord`: one watchable URL on a project. */
export interface RegistryProjectUrl {
  id: string;
  label: string;
  url: string;
  sortOrder: number;
  startRule: ProjectUrlStartRule | null;
}

export interface ComponentOwnershipMapping {
  id: string;
  observedSurfaces: string[];
  component: string;
  packageOrModule: string | null;
  primaryProjectId: string;
  repository: string | null;
  consumerProjectIds: string[];
  integrationHosts: string[];
  releaseArtifact: string | null;
  versioningMechanism: string | null;
  deploymentSteps: string[];
  environments: string[];
  allowedTicketPrefix: string;
  evidence: string[];
  confidence: number;
  unresolvedAlternatives: string[];
  version: number;
  updatedAt: string;
  updatedBy: string;
}

export interface ComponentRoutingRequest {
  observedSurface?: string | null;
  component?: string | null;
  navigationProjectId?: string | null;
}

export interface ComponentRoutingResolution {
  observedSurface: string | null;
  component: string | null;
  packageOrModule: string | null;
  navigationProject: { id: string; shortCode: string; displayName: string } | null;
  primaryProject: { id: string; shortCode: string; displayName: string } | null;
  primaryProjectId?: string | null;
  projectShortCode?: string | null;
  repository: string | null;
  consumerProjects: { id: string; shortCode: string; displayName: string }[];
  integrationHosts: string[];
  releaseArtifact: string | null;
  versioningMechanism: string | null;
  deploymentSteps: string[];
  environments: string[];
  allowedTicketPrefix: string | null;
  storageProjectId: string | null;
  evidence: string[];
  confidence: number;
  routingConfidence?: number;
  unresolvedAlternatives: string[];
  requiresQuestion: boolean;
  questionReason: string | null;
  preview: string;
  mappingId: string | null;
  mappingVersion: number | null;
}

/** Mirrors backend `ProjectUrlSuggestion` from `GET .../url-suggestions`. */
export interface ProjectUrlSuggestion {
  label: string;
  url: string | null;
  command: string;
  cwd: string | null;
  port: number | null;
  /** `package-json` | `angular-json` | `readme`. */
  source: string;
}

/** AGT-2180 — stable classification vocabulary for URL Preview diagnostics. */
export type ProjectUrlDiagnosisClass =
  | 'not-started' | 'starting' | 'command-unavailable' | 'invalid-cwd'
  | 'process-exited' | 'port-in-use' | 'port-never-opened' | 'timeout' | 'http-error-response'
  | 'content-not-renderable' | 'invalid-configuration' | 'running' | 'local-only';

/** AGT-2180 — bounded, redacted evidence snapshot behind the offline card. */
export interface ProjectUrlDiagnostic {
  classification: ProjectUrlDiagnosisClass;
  summary: string;
  recommendedAction: string;
  command: string | null;
  cwd: string | null;
  url: string | null;
  configuredPort: number | null;
  processCreated: boolean;
  exitCode: number | null;
  stdoutTail: string;
  stderrTail: string;
  timedOut: boolean;
  portReachable: boolean;
  httpStatus: number | null;
  contentReady: boolean;
  startupFailureReason?: 'process-exit' | 'port-in-use' | 'silence-timeout' | 'startup-limit' | null;
  occupyingProcessId?: number | null;
  occupyingProcessName?: string | null;
  /** Browser embedding evidence when response headers or the iframe can decide it. */
  iframeReady?: boolean | null;
  /** Bounded blocking X-Frame-Options/CSP evidence, when present. */
  framePolicy?: string | null;
  checkedAt: string;
}


/**
 * F45a / ADR-0042 — flat project summary returned by `GET /api/projects`
 * and embedded under `WorkspaceListItem.projects`. Mirrors backend
 * `ProjectSummary`.
 */
export interface RegistryProjectSummary {
  sourceType: ProjectSourceType;
  id: string;
  displayName: string;
  shortCode: string;
  workspaceId: string;
  color: string | null;
  cliDefault: string | null;
  modelDefault: string | null;
  sortOrder: number;
  storageLocation: string;
  repositoryPath: string | null;
  rootPath: string | null;
  /** Folder inside the repository where the CLI starts; null for the repository itself. */
  repositorySubfolder?: string | null;
  /** Local cards retaining their starting configuration after a settings update. */
  configurationAppliesAfterJobIds?: string[];
  /** Well-known repository URL (`urls[id=repo]`) projected for project basics editing. */
  repositoryUrl: string | null;
  /** Optional read-only git ref supplying the complete project Wiki. */
  wikiSourceBranch?: string | null;
  /** Configured watchable URLs, ordered; empty for most projects. */
  urls: RegistryProjectUrl[];
  ownershipMappings?: ComponentOwnershipMapping[];
  archived: boolean;
  createdAt: string;
}

export interface CreateRegistryProjectRequest {
  createRepository?: {
    owner: string;
    name: string;
    visibility: 'public' | 'private';
    template: 'static-web' | 'container-service' | 'web-app';
  };
  workspaceId: string;
  displayName: string;
  shortCode?: string;
  cliDefault?: CliType;
  modelDefault?: string | null;
  color?: string | null;
  /**
   * Optional CLI working directory. Without this, a project has no
   * auto-pickup runner until someone sets it later via project settings
   * (or hand-edits the gitignored appsettings.Local.json WatchPaths entry).
   */
  rootPath?: string;
  repositoryPath?: string;
  /** Folder inside the repository, instead of an absolute {@link rootPath}. */
  repositorySubfolder?: string;
  repositoryUrl?: string;
  /** Empty follows the default branch of the repository. */
  integrationBranch?: string;
  executionRunner?: string;
}

export type ProjectSourceType = 'local-folder';

/**
 * F45a / ADR-0042 — workspace listing entry returned by `GET /api/workspaces`.
 * Mirrors backend `WorkspaceListItem`; embeds the active (non-archived)
 * projects so the sidebar can render in a single round-trip.
 */
export interface RegistryWorkspaceListItem {
  id: string;
  displayName: string;
  sortOrder: number;
  isDefault: boolean;
  color: string | null;
  createdAt: string;
  projects: RegistryProjectSummary[];
}

export interface CliExecution {
  jobId: string;
  taskKey: string;
  processId: number;
  startedAt: string;
  status: string;
  exitCode: number | null;
  durationSeconds: number | null;
  model: string | null;
  thinkingLevel?: string | null;
  runOutcome?: string | null;
}

/**
 * ASS-1751: the ways a `3-progress` card can look "untouched".
 * - `active` — a run process is alive and occupies a parallelism slot.
 * - `continuing-after-restart`: the replacement backend verified and adopted
 *   the same durable local worker.
 * - `failed-backoff` — the last run failed and a rapid-crash backoff is still
 *   in effect; the task is waiting for re-pickup (carries `backoffUntil`).
 * - `failed-idle` — the last run failed (or a fail-without-progress streak is
 *   recorded) but nothing is running.
 * - `no-active-run`: no live run, no recorded failure; e.g. an orphan after a
 *   backend restart awaiting re-pickup.
 *
 * AGT-2703: the backend classifies every kind except `failed-backoff`, which is
 * derived here. Deciding it needs a clock, and a board response that depends on
 * the instant it was served can never be validated with an ETag; the backend
 * therefore sends the kind the card shows once the backoff has elapsed, plus
 * `backoffUntil`. Use `resolveRunActivityKind` rather than reading `kind`
 * directly whenever the backoff state matters.
 */
export type TaskRunActivityKind = 'active' | 'continuing-after-restart' | 'failed-backoff' | 'failed-idle' | 'no-active-run';

/**
 * Read-time visibility projection for a `3-progress` task (ASS-1751). Purely
 * informational — it carries no behavior; the kanban card and the task-detail
 * header render a small, quiet status pill from it. Present only on
 * Progress-lane tasks; absent (null/undefined) on every other lane.
 */
export interface TaskRunActivity {
  kind: TaskRunActivityKind;
  /** OS process id of the live run; set for active and restart-continuation runs. */
  processId?: number | null;
  /**
   * UTC ISO instant the rapid-crash backoff expires, whenever the runner has
   * one on record, including one that has already elapsed. Never set on a live
   * run. `resolveRunActivityKind` compares it against the client clock to
   * decide whether the card reads `failed-backoff` (AGT-2703).
   */
  backoffUntil?: string | null;
  /** Consecutive fail-without-progress attempts recorded for this task (0 when none). */
  attempt: number;
  /** One-line last-error summary mirrored from the outcome issue; null when unknown. */
  lastError?: string | null;
}

export interface TaskLiveStep {
  stepId: string;
  displayName: string;
  kind: string;
  startedAt?: string | null;
  model?: string | null;
  cliType?: string | null;
}

export interface TaskLiveStepPreview {
  stepId: string;
  displayName: string;
}

export interface TaskLiveQueue {
  kind: 'runner' | 'review' | string;
  /** One-based slot position. Absent while waiting between passes; see `reason`. */
  position?: number | null;
  /**
   * Human-readable reason there is no `position`, e.g. "waiting for review
   * executor: ...", or, with `reasonCode`, why the runner is not picking the card.
   */
  reason?: string | null;
  /**
   * AGT-3579: `RunnerPickupWaitCodes` token for a Ready card the runner is not
   * picking (runner gate or candidate skip). Absent when no reason is recorded.
   */
  reasonCode?: RunnerPickupWaitCode | string | null;
  /**
   * AGT-3094: `reviewing` while a review executor holds the ReviewAttempt lease,
   * `retry-scheduled` while a lost review waits for its automatic retry (AGT-3690),
   * `stalled` when nothing will review the delivery without an operator,
   * `integration` after review passes, `capacity-wait` while a claimed run has
   * no provider sign-in yet (AGT-5481), else `queued`.
   * Absent on payloads from older servers; read it as `queued`.
   */
  state?: TaskLiveQueueState;
  /** Executor holding the review lease; set only while `reviewing`. */
  executorId?: string | null;
  /** UTC instant the review lease was acquired (`reviewing`) or the sign-in wait began (`capacity-wait`). */
  since?: string | null;
  /** Terminal review outcome token behind a `stalled` or retrying review. */
  outcome?: string | null;
  /** AGT-3690: why the current review attempt ended without a verdict. */
  lost?: TaskLiveReviewLoss | null;
  /** AGT-3690: the automatic retry that comes next; set only while `retry-scheduled`. */
  retry?: TaskLiveReviewRetry | null;
  /**
   * AGT-3840: the capability keys the review executor refused this attempt
   * for. Outranks host load: load passes, a missing key does not.
   */
  unclaimable?: TaskLiveReviewUnclaimable | null;
}

/** AGT-3840: why the review executor could not claim the current attempt. */
export interface TaskLiveReviewUnclaimable {
  capabilities: readonly string[];
  /** Runner identity that refused; the Execution Hosts row id. */
  executorId?: string | null;
  hostId?: string | null;
  /** Backend `HeldCapabilityCauses` token for the first key. */
  cause?: string | null;
  /** Probe detail behind the first key, when the executor advertised it. */
  detail?: string | null;
  observedAt?: string | null;
}

/**
 * AGT-3690: `retry-scheduled` is a review attempt that was lost (see `lost`)
 * while its automatic retry is due (see `retry`).
 */
export type TaskLiveQueueState = 'queued' | 'reviewing' | 'stalled' | 'integration' | 'retry-scheduled' | 'capacity-wait';

/** AGT-3690: the cause of a lost review attempt, as the card names it. */
export interface TaskLiveReviewLoss {
  /** `host-restarted` when the review daemon restarted under the attempt. */
  cause: 'host-restarted' | 'infrastructure' | string;
  /** The review report's classification, e.g. `ExecutorRestarted`. */
  classification?: string | null;
  /** Host that held the lost lease. */
  hostId?: string | null;
  /** Runner identity that held the lost lease. */
  executorId?: string | null;
  /** UTC instant the attempt ended. */
  at?: string | null;
}

/** AGT-3690: the scheduled automatic review retry within its budget. */
export interface TaskLiveReviewRetry {
  /** One-based retry number; absent on a retry scheduled before it was recorded. */
  number?: number | null;
  budget: number;
  dueAt: string;
  /**
   * AGT-3848: latest instant the stranding watchdog parks the card when the
   * retry has not started after `dueAt`. Absent on payloads from older servers.
   */
  parkAt?: string | null;
}

export interface TaskLiveStatus {
  attempt: number;
  activeStep?: TaskLiveStep | null;
  nextSteps: TaskLiveStepPreview[];
  queue?: TaskLiveQueue | null;
  latestEventAt?: string | null;
}

export interface CliOutputLine {
  timestamp: string;
  stream: string;
  text: string;
  /**
   * Set by the host conversation-projection guard
   * (`features/task-detail/components/conversation-projection.ts`) when `text`
   * was redacted to the `[internal event]` marker because the original line was
   * a raw stream-json transport frame. Holds the original raw JSON so Trace /
   * Verbose-Debug can disclose it on demand; the readable chat only ever shows
   * the marker.
   */
  internalDetail?: string;
}

/**
 * The CLI output after a position. With `startOver` the lines are the whole
 * output and replace the lines the page has. `position` goes into the next
 * request; it is null when the server knows no positions.
 */
export interface CliOutputDelta {
  startOver: boolean;
  position: string | null;
  lines: CliOutputLine[];
}

export interface ProjectRunnerStatus {
  projectName: string;
  mode: string;
  activeJobId: string | null;
  activeExecution: CliExecution | null;
  quotaFallbackModel?: string | null;
  quotaFallbackReason?: string | null;
  queuedJobIds: string[];
  /**
   * Human-readable reason recorded the last time the runner mode changed
   * (e.g. `auto-failure circuit-breaker: 3x same job 'foo' did not reach
   * review`, `api-toggle`, `supervisor pause: ...`). Lets the lane chip
   * distinguish operator-initiated `manual` / `paused` transitions from
   * system-initiated ones. Null on legacy in-memory records.
   */
  modeReason?: string | null;
  /** UTC timestamp when the mode last changed. Null when not recorded. */
  modeChangedAt?: string | null;
  /**
   * Coarse classification of where the current mode came from. One of
   * `user`, `circuit-breaker`, `supervisor`, `system`. Computed on the
   * backend from `modeReason` so the frontend does not have to re-implement
   * the heuristic on every render.
   */
  modeSource?: 'user' | 'circuit-breaker' | 'supervisor' | 'system' | string | null;
  /** Current global auto-failure breaker state; `cooldown` means auto-resume is scheduled. */
  breakerState?: 'cooldown' | string | null;
  /** UTC instant when the global breaker cooldown expires. */
  breakerCooldownUntil?: string | null;
  /** Human-readable reason for the active global breaker cooldown. */
  breakerReason?: string | null;
  /** Account-level CLI capabilities temporarily held until their reset/probe time. */
  providerLimits?: ProviderLimitStatus[];
  /** Number of global breaker trips since backend startup. */
  breakerTripCount?: number;
  /**
   * Backend role assigned via `Runner:Role` config (ADR-0044). `orchestrator`
   * runs the auto-pickup loop (stable seat); `test-subject` structurally
   * disables auto-pickup so the dev backend can be observed by Playwright
   * specs without racing stable on the shared workspace. Defaults to
   * `orchestrator` when older backends return without the field.
   */
  role?: 'orchestrator' | 'test-subject' | string | null;
  /**
   * Mode the operator asked for while tasks were still running. Non-null only
   * when a `PUT /api/runner/{project}/mode` with `manual` / `paused` arrived
   * while tasks were active. Auto admission closes immediately, and the runner
   * applies the value after the request-time active set drains. See ADR-0044.
   */
  pendingMode?: string | null;
  /** Job id of the sole remaining request-time task; null while several remain. */
  pendingModeWillApplyAfter?: string | null;
  /** Remaining tasks from the active snapshot captured when the change was requested. */
  pendingModeActiveTaskCount?: number;
  /** Title of the sole remaining snapshot task, when exactly one remains. */
  pendingModeActiveTaskTitle?: string | null;
  /** ADR-0052: the project's concurrency cap, clamped to at least 1. */
  maxParallelism?: number;
  /** ADR-0052: how many of the `maxParallelism` slots a running task fills. */
  occupiedSlots?: number;
  /** Free-text rationale of the last pick decision or candidate skip. */
  lastPickReason?: string | null;
  /** AGT-3579: the runner gate that ended the last pickup tick; null when it reached the candidates. */
  pickupGate?: RunnerPickupWait | null;
  /** AGT-3579: candidates the last pickup pass skipped; empty while `pickupGate` is set. */
  pickupSkips?: RunnerPickupSkip[];
}

/** AGT-3579: mirrors backend `RunnerPickupWaitCodes`. */
export type RunnerPickupWaitCode =
  | 'manual-mode' | 'paused' | 'breaker-cooldown' | 'pending-mode' | 'test-subject'
  | 'build-profile' | 'slots-full' | 'load-throttle' | 'provider-limit' | 'quota-defer'
  | 'parallel-conflict';

/** AGT-3579: why the runner is not picking; mirrors backend `RunnerPickupWait`. */
export interface RunnerPickupWait {
  code: RunnerPickupWaitCode | string;
  /** One operator-facing sentence. */
  detail: string;
}

/** AGT-3579: one Ready candidate the last pickup pass skipped. */
export interface RunnerPickupSkip extends RunnerPickupWait {
  jobId: string;
}

export interface ProviderLimitStatus {
  cliType: string;
  observedAt: string;
  limitedUntil: string;
  reason: string;
  resetTimeReported: boolean;
}

export interface RunnerStatus {
  projects: Record<string, ProjectRunnerStatus>;
  /** Active bounded local npm-shim repair failures; healthy CLIs are omitted. */
  cliRepairs?: LocalCliRepairStatus[];
}

export interface LocalCliRepairStatus {
  cliType: string;
  /** `detected` is a broken install journalled on sight, before its repair attempt. */
  outcome: 'repaired' | 'failed' | 'detected' | string;
  occurredAt: string;
  versionBefore?: string | null;
  versionAfter?: string | null;
  detail: string;
}

/**
 * Cycle 5 single-round-trip snapshot for the project-detail panel.
 * Returned by GET /api/projects/{projectName}/snapshot. Matches the
 * anonymous-object shape that ProjectSnapshotEndpoints emits; the
 * standalone endpoints (settings, runner-status, orchestrator-log,
 * orchestrator-session, review-decisions-pending, runner-pending-decisions)
 * remain available so other consumers don't churn.
 */
export interface ProjectSnapshot {
  project: string;
  capturedAt: string;
  paths: {
    path: string;
    rootPath: string | null;
    repositoryPath: string | null;
  };
  settings: {
    autoCommit: boolean;
    crashRecoveryEnabled: boolean;
    automaticFailureContinuationsEnabled?: boolean;
    maxDeliveredReviewRounds?: number;
    maxAutoReissueAttempts?: number;
    autoPushStrategy: 'never' | 'on-completed' | 'always-immediate';
    integrationBranch?: string | null;
    runnerMode: string | null;
    orchestratorModel: string | null;
    /** AGT-2839: project override for integration-gate review reuse; null inherits. */
    integrationGateReviewReuse?: boolean | null;
    /** AGT-2839: the reuse value the merge gate actually applies. */
    integrationGateReviewReuseEffective?: boolean;
    maxReviewConcernRounds?: number;
    scopedReviewAfterFinding?: boolean;
    scopedReviewMaximumDeltaFiles?: number;
    /** AGT-3965: the project's testing strategy; a project without a stored value is fast. */
    testingStrategy?: TestingStrategy;
    /** AGT-3965: every strategy with the one sentence the settings page shows. */
    testingStrategies?: TestingStrategyOption[];
    /** AGT-3965: whether develop gets the post-merge runs fast and balanced rely on. */
    postMergeCoverage?: PostMergeCoverage | null;
    /** AGT-3310: per-card test placement, derived from testingStrategy since AGT-3965. */
    testingPerCard?: 'affected' | 'full';
    /** F35: every lane resolved to its effective sort strategy (defaults filled in). */
    laneSortStrategies?: Record<string, string>;
  };
  runnerStatus: ProjectRunnerStatus | null;
  orchestratorLogTail: OrchestratorLogEntry[];
  orchestratorSession: OrchestratorSession | null;
  reviewDecisionsPending: { jobId: string; title: string; reason: string | null }[];
  runnerPendingDecisions: { jobId: string; title: string; kind: string; reason: string | null; detectedAt: string }[];
  /** PUB-1: derived publish targets + pending deltas for the Hub publish badges. */
  publishTargets: PublishTarget[];
  queueHealth: ProjectQueueHealth;
}

/** AGT-3965: testing.strategy values. */
export type TestingStrategy = 'fast' | 'balanced' | 'strict';

export interface TestingStrategyOption {
  id: TestingStrategy;
  sentence: string;
  isDefault: boolean;
}

/** AGT-3965: answer of the post-merge coverage check (PostMergeCoverage on the backend). */
export interface PostMergeCoverage {
  project: string;
  strategy: TestingStrategy;
  state: 'not-expected' | 'current' | 'pending' | 'missing' | 'unknown';
  developTipSha: string | null;
  lastReportedTipSha: string | null;
  lastReportedAtUtc: string | null;
  lastNightlyResultAtUtc?: string | null;
  nightlyOverdue?: boolean;
  message: string;
  missing: boolean;
}

/** AGT-3965: answer of GET /api/projects/{name}/testing. */
export interface ProjectTesting {
  strategy: TestingStrategy;
  stored: boolean;
  sentence: string;
  perCard: 'affected' | 'full';
  mode: 'pre-merge' | 'post-merge';
  effectiveMode: 'pre-merge' | 'post-merge';
  postMergeCoverage: PostMergeCoverage | null;
  strategies: TestingStrategyOption[];
}

/**
 * PUB-1 - a derived publish target for a project, rendered as a Hub badge like
 * "NuGet 0.3.1 -> 4 commits pending". Repo-fact-derived and read-only. A package
 * that has never been released carries `firstPublishPending` (no version, no
 * count); `pendingCount === 0` is a quiet state (no badge). `pendingCount` is
 * null when no baseline could be derived from git (see `referenceKind === 'none'`).
 */
export interface PublishTarget {
  releaseCommand?: string | null;
  releaseBranch?: string | null;
  /** Stable id: 'package:npm', 'package:nuget', or 'website'. */
  id: string;
  /** Wire value is the camelCase enum name (JsonStringEnumConverter). */
  kind: 'package' | 'website';
  /** 'npm' | 'nuget' for packages; null for websites. */
  ecosystem: string | null;
  /** Short label the badge renders: 'npm', 'NuGet', 'Website'. */
  label: string;
  /** Package id/name (e.g. 'coding-agent-chat'); null for websites / unknown. */
  packageName: string | null;
  /** Current published version (e.g. '0.3.1'); null when never released. */
  currentVersion: string | null;
  /** A package with a release workflow but no tag: never published. */
  firstPublishPending: boolean;
  /** Merged commits since the reference touching this target's scope; null = no baseline. */
  pendingCount: number | null;
  /** How the baseline was set: 'tag' | 'release-tag' | 'pages-branch' | 'none'. */
  referenceKind: string;
  /** The reference the baseline resolves to (tag name or date); null for 'none'. */
  reference: string | null;
}

export type PublishAutomationMode = 'manual' | 'suggest' | 'auto';

export interface PublishPendingTask {
  taskId: string;
  taskKey: string;
  title: string;
  taskType: 'bug' | 'feature' | 'chore';
}

export interface PublishWorkflowRun {
  project: string;
  targetId: string;
  workflow: string;
  runId: number | null;
  status: string;
  conclusion: string | null;
  version: string | null;
  url: string | null;
  triggeredAt: string;
  error: string | null;
}

export interface PublishActionPanel {
  project: string;
  target: PublishTarget;
  automationMode: PublishAutomationMode;
  pendingTasks: PublishPendingTask[];
  suggestedVersion: string | null;
  notice: string | null;
  lastRun: PublishWorkflowRun | null;
}

/**
 * PUB-1 - per-task publish chip signal folded onto an accepted task
 * (`TaskInfo.publishSignal`): which publish targets the task's merged work is
 * publishable to. Renders "publishable: npm, website" on the card / detail.
 */
export interface TaskPublishSignal {
  /** Target ids the task is publishable to ('package:npm', 'website', ...). */
  targetIds: string[];
  /** Short labels for the chip, in target order (e.g. 'npm', 'Website'). */
  labels: string[];
}

export type TestRunMatchQuality = 'none' | 'perfect' | 'contains-diff' | 'does-not-contain-diff';
export type TestEvidenceState = 'unassigned' | 'pending' | 'proven' | 'failed' | 'not-proven' | 'not-applicable';

export interface TaskTestEvidenceSource {
  kind: 'project-test-run' | 'review-build-tests' | 'review-aspects' | 'build-test-gate' | 'pre-develop-build-gate' | 'pre-main-test-gate' | string;
  id: string;
  commit: string;
  /** `integration-red` (AGT-3812): the command is already red on the integration branch without the change. */
  result: 'passed' | 'blocked' | 'failed' | 'integration-red' | 'not-proven' | 'not-applicable' | string;
  observedAt: string | null;
  summary: string;
  reason: string;
  reportRef: string;
  /** Task-folder file with the output the reason cites; set for an `integration-red` review verdict. */
  outputRef?: string | null;
}

export interface TaskTestRunEvidence {
  runId: string | null;
  runCommit: string | null;
  runState: 'planned' | 'running' | 'completed' | null;
  runResult: 'passed' | 'failed' | 'canceled' | null;
  matchQuality: TestRunMatchQuality;
  direction: 'none' | 'exact' | 'after' | 'before';
  distance: number | null;
  diffContained: boolean;
  evidenceState: TestEvidenceState;
  awaitingEvidence: boolean;
  summary: string;
  /** SHA-linked task-owned grades and gate logs that complement project TestRunStore runs. */
  sources?: TaskTestEvidenceSource[];
  /** Card-only short source label and count; detail carries the source rows. */
  sourceCount?: number;
  sourceLabel?: string | null;
}

/** Which review plane produced a {@link ReviewAttempt}. */
export type ReviewPlane = 'local' | 'remote';

/** One row of a Remote Review attempt's aspect verdict table. */
export interface ReviewAspectVerdict {
  reviewer?: string | null;
  aspect: string;
  status: string;
  classification: string;
  summary: string;
}

/**
 * One review round, from either plane, normalized to a single shape
 * (AGT-2717). Mirrors backend `AgentStudio.Review.ReviewAttempt`.
 */
export interface ReviewAttempt {
  plane: ReviewPlane;
  attemptId: string;
  receivedAt: string | null;
  /** Remote: the report's `outcome` (e.g. `Pass`, `ProductFailure`). Local: the grade step's `verdict`. */
  outcome: string | null;
  /** Quality grade A-D for a local grade attempt; null otherwise. */
  grade: string | null;
  buildTestsResult: 'passed' | 'failed' | 'integration-red' | 'not-proven' | string;
  buildTestsReason: string | null;
  /** Empty for a local attempt; the local grade step carries no per-aspect breakdown. */
  aspects: ReviewAspectVerdict[];
  findingRechecks?: {
    id: string;
    disposition: 'addressed' | 'still-present' | 'withdrawn' | 'not-rechecked';
    subject?: string | null;
    reason?: string | null;
  }[] | null;
  subjectSha: string | null;
  reportRef: string;
  /**
   * True when this attempt classified a candidate verify failure against a
   * cached baseline result instead of re-running the baseline (AGT-2843).
   */
  baselineReused?: boolean;
  /**
   * The grade's citation for that reuse, e.g.
   * `baseline result reused from attempt r-17 (2h 5m)`; null when every
   * baseline of this attempt was executed by the attempt itself.
   */
  baselineReuse?: string | null;
  /**
   * True when this ReviewInfra successor carried passed verify results over
   * from the failed attempt instead of executing them (AGT-2841).
   */
  verifyReused?: boolean;
  /**
   * The grade's per-step citation for that reuse, e.g.
   * `verify-1: verify result reused from attempt r-17 (4m)`; null when every
   * verify command of this attempt ran in it.
   */
  verifyReuse?: string | null;
  /**
   * The agent-host release of the detached worker that produced this verdict,
   * and the release of the daemon that reported it (AGT-2863). A review-daemon
   * restart adopts running workers instead of discarding their gate work, so
   * the two can differ. Null on a local attempt and on a remote report written
   * before this provenance existed.
   */
  workerReleaseId?: string | null;
  daemonReleaseId?: string | null;
  /**
   * `graded by release <old>, current <new>` when a superseded worker release
   * produced this verdict; null otherwise. Reporting only - the verdict stands.
   */
  workerReleaseSuperseded?: string | null;
  /**
   * `graded by release <id> (commit <sha>), which differs from Stable <version>
   * (<sha>)` when the grading host did not run the Stable build when the report
   * arrived (AGT-3689); null otherwise. Reporting only - the verdict stands.
   */
  workerReleaseStable?: string | null;
}

/** A blocking aspect on the latest review attempt, with its quoted reason. */
export interface ReviewProjectionBlockingAspect {
  aspect: string;
  reason: string;
}

export type ReviewDeliveryStatus = 'integrated' | 'gate-failed' | 'not-attempted';

/** Is this task's reviewed work actually in develop/main, derived from the integration timeline. */
export interface ReviewDeliveryState {
  status: ReviewDeliveryStatus;
  reason: string | null;
}

/**
 * One option the parking run had already weighed. Same field names the
 * decision-card work (Dossier AGT-W54) specifies for a decision card's options,
 * so a park of type `operator-decision` becomes a decision card by copying the
 * block rather than translating between two formats. Mirrors backend
 * `ParkedDecisionOptionStatus`.
 */
export interface ParkedDecisionOption {
  id: string;
  label: string;
  consequences: string | null;
  recommended: boolean;
}

/** The question a parked card waits on. Mirrors backend `ParkedDecisionStatus`. */
export interface ParkedDecision {
  /** The park slug, kept as an identifier only - never shown as the question. */
  questionId: string;
  /** One sentence a person can answer; empty when the parking run stated none. */
  question: string;
  options: ParkedDecisionOption[];
  /** Repository-relative documents the run named as the write-up of the question. */
  documents: string[];
  /** Linked decision card, once decision cards exist. */
  decisionCardKey: string | null;
}

/**
 * Why a card is parked, what would clear it, and whether anything has checked
 * lately. Mirrors backend `ParkedBlockerStatus`; read-time only.
 */
export interface ParkedBlockerStatus {
  /** Unabridged command and test facts from the failed gate or review receipt. */
  failureEvidence?: string | null;
  /** Escalation category, or `operator-decision` for a manual park. */
  blockerType: string;
  /** Absent on board cards; /details/overview carries it. */
  conditionKind?: string;
  /** Absent on board cards; /details/overview carries it. */
  conditionDescription?: string;
  parkedAt: string;
  /** Read-time age; absent on board cards, which derive it from `parkedAt`. */
  parkedForSeconds?: number;
  /** The original freetext park reason, verbatim. */
  reason: string;
  /**
   * Lane-change cause that parked the card (`acceptance-integration-failed`,
   * `escalated`, ...). AGT-3586: the park copy is chosen from it. Absent on
   * markers written before the field existed.
   */
  cause?: string | null;
  /** Short qualifier of `cause`, e.g. `missing-delivery` or an escalation category. */
  causeDetail?: string | null;
  /**
   * Latest sweep verdict: `blocked`, `recallable`, or `undeterminable`.
   * Absent on board cards; /details/overview carries it.
   */
  recallStatus?: string;
  lastEvaluatedAt: string | null;
  detail: string;
  lane: string;
  decision: ParkedDecision | null;
  needsInputFile: string | null;
  evaluationAgeSeconds: number | null;
  /** The last verdict is absent or too old to present as current. */
  evaluationStale: boolean;
  /** This park waits for a person's choice, not for a fix. */
  requiresDecisionCard: boolean;
}

export type ReviewDecisionSource = 'parked-blocker' | 'escalation-event' | 'lane-change' | null;

/** Whether a human decision is pending on this card, and where that fact came from. */
export interface ReviewDecisionRequired {
  required: boolean;
  source: ReviewDecisionSource;
  reason: string | null;
}

/**
 * Canonical, task-scoped projection of every review attempt across both
 * planes (AGT-2717). Mirrors backend `AgentStudio.Review.ReviewProjectionView`.
 */
export interface ReviewProjectionView {
  /** Newest first. */
  attempts: ReviewAttempt[];
  rounds: number;
  roundBudget?: { delivered: number; maximum: number; spentBy: string | null } | null;
  latestPlane: ReviewPlane | null;
  latestOutcome: string | null;
  latestReceivedAt: string | null;
  /** Non-build-tests aspects blocking the latest attempt, empty when the latest attempt passed clean. */
  blockingAspects: ReviewProjectionBlockingAspect[];
  delivery: ReviewDeliveryState;
  decisionRequired: ReviewDecisionRequired;
  /** Whether a Human Review card can be accepted without the Owner; absent on the projection of a board card. */
  acceptanceHint?: ReviewAcceptanceHint | null;
}

/** The server's answer of the one acceptance rule for operators. It admits nothing by itself. */
interface ReviewAcceptanceHint {
  acceptable: boolean;
  reasons: { code: string; detail: string; facts: { source: string; detail: string; finding?: string | null }[] }[];
}

export interface CrashRecoveryPending {
  id: string;
  /** First dirty-file time, kept for historical display compatibility. */
  createdAt: string;
  /** Timestamp and boot identity of this backend's recovery finding. */
  detectedAt?: string;
  bootId?: string;
  projectName: string;
  jobId: string | null;
  repoRoot: string;
  files: string[];
  unknownBlobs?: string[];
  branch?: string;
  behindCommits?: number;
  insertions?: number;
  deletions?: number;
  indexLock?: string | null;
  requiresSecondConfirmation?: boolean;
  message: string;
  reason: string;
  classification: 'trivial' | 'review-required' | 'ref-drift';
}

export interface CrashRecoveryActionResult {
  status: 'committed' | 'dismissed' | 'failed' | 'not-found' | 'nothing-to-commit' | string;
  pending: CrashRecoveryPending | null;
  commitSha: string | null;
  error: string | null;
}

export interface ProjectQueueHealthLocation {
  id: string;
  lane: string;
  hasJobJson: boolean;
  path: string;
}

export interface ProjectQueueHealthDuplicate {
  id: string;
  locations: ProjectQueueHealthLocation[];
}

export interface ProjectQueueHealthStateMismatch {
  id: string;
  lane: string;
  state: string | null;
  path: string;
}

export interface ProjectQueueHealth {
  severity: 'ok' | 'warning' | 'critical' | string;
  issueCount: number;
  missingJobJson: ProjectQueueHealthLocation[];
  duplicates: ProjectQueueHealthDuplicate[];
  stateMismatches: ProjectQueueHealthStateMismatch[];
}

export interface CliSettings {
  path: string;
  available: boolean;
  version: string | null;
  hasToken: boolean;
}

// ── End of shared kernel ──
//
// Cycle 9i: Feature-specific types (quota, cli catalog/usage,
// project-token-usage, etc.) are no longer re-exported from this file.
// Import them from the relevant feature barrel instead, e.g.:
//
//   import type { QuotaReport } from '../features/quota';
//   import type { CliUsageReport } from '../features/cli';
//   import type { ProjectTokenHeatmap } from '../features/project-token-usage';
//
// See frontend/AGENTS.md "Feature folders + barrel imports" for the
// rule and rationale.

import type { CardConnections } from '../models/card-connections.model';
import type { CardDelivery } from '../models/card-delivery.model';
import { AuthSessionState } from './auth.service';
import { ProjectSettingsReads } from './project-settings-reads.service';
import { projectRegistryIdentity, type TaskServerProjectRegistryEntry } from '../models/project-registry';
import { computed, Injectable, signal, inject } from '@angular/core';
import { HttpClient, HttpErrorResponse, HttpHeaders, HttpParams } from '@angular/common/http';
import { Subject, catchError, finalize, forkJoin, map, of, switchMap, take, tap, throwError, timer, type Observable } from 'rxjs';
import { isGitFactsWarming, retryWhileWarming } from '../utils/git-facts-warming';
import { ReadStatus } from '../utils/first-load';
import { sortLaneLikeBoard } from './lane-sort.util';
import type { CardTestsView } from '../models/card-tests.model';
import type { ShortBriefResponse } from '../models/short-brief';
import type { TaskCore, TaskResource, ResourceName, TaskSkillsData } from '../models/task-core.model';
import type {
  ArchivedTasksResponse,
  BoardCardReference,
  BatchMoveItemInput,
  BatchMoveJobResponse,
  BriefCheckRecord,
  CreateTaskRequest,
  GroupedJobs,
  GroupedJobsResponse,
  TaskArtifactsResponse,
  TaskFileHistoryEntry,
  ResultHistoryDocument,
  ResultHistoryEntry,
  ResultHistoryLegacyState,
  ResultHistoryList,
  TaskFileSourceScope,
  TaskDetail,
  TaskInfo,
  ExclusiveMark,
  FileGenerationMeta,
  WatchPathEntry,
  RegistryWorkspaceListItem,
  CrashRecoveryActionResult,
  CrashRecoveryPending,
  CliOutputDelta,
  CliOutputLine,
  RunnerStatus,
  CliSettings,
  TaskOrderItem,
  ContextUsageSnapshot,
  CliType,
  ContinueMode,
  ContinueRoundBase,
  ContinueTaskResponse,
  FailureContinuationCheck,
  ProjectSnapshot,
  PromoteToCodingResponse,
  CreateRegistryProjectRequest,
  RegistryProjectSummary,
  ProjectUrlDiagnostic,
  ProjectUrlStartRule,
  ProjectUrlSuggestion,
  ProjectUrlProcessSnapshot,
  PublishActionPanel,
  PublishAutomationMode,
  PublishWorkflowRun,
  ReviewProjectionView,
  TaskDeliveryClaimAnswer,
  DecisionActionResponse,
  ProjectTesting,
  TestingStrategy,
} from '../models/task.model';
import { boardCardReferenceKey, STATE_TO_LANE, TaskState } from '../models/task.model';
import type { CouncilFindingAction, CouncilReactionDisposition } from '../models/council-review.model';
import type { ClaudeSessionResponse } from '../features/claude';
import type { CliModelCatalog, CliCompletionContract, CliUsageReport, ModelMigrationCatalog } from '../features/cli';
import type { GitFileChange, GitStatus, TaskCommitDetail, TaskProvenanceView } from '../features/git';
import type {
  OrchestratorLogResponse,
  OrchestratorSessionResponse,
  OrchestratorContextDigest,
  OrchestratorChatResponse,
  OrchestratorChatTurn,
  OrchestratorChatTurnAccepted,
  OrchestratorChatTurnEventPage,
  OrchestratorChatFollowUpList,
  OrchestratorChatFollowUpQueued,
  OrchestratorChatSendNowAccepted,
  ChatOpinionAccepted,
  ChatOpinionPreview,
  ChatRecipientResponse,
} from '../features/orchestrator';
import type {
  ProjectTokenUsageSummary,
  ProjectTokenHeatmap,
  ProjectExpensiveJobsResponse,
  ProjectJobTokenDetail,
  ProjectPipelineCostTimeline,
  ReviewObservationReport,
} from '../features/project-token-usage';
import type {
  RunTimeline,
  RunCommitsResponse,
  RunFilesResponse,
  RunDiffResponse,
  RunContextResponse,
} from '../domain/tokens/run-timeline.model';
import type { TaskTimelineEvent } from '../features/task-timeline';
import type {
  TaskPipelineResponse,
  PipelineCatalogue,
  PipelineStepProbeResult,
  PipelineStepSetting,
  PipelineStepCondition,
  StepPromptsResponse,
  PipelineHealthSnapshot,
  OperatorSweepProjection,
} from '../features/task-pipeline';
import type { TaskPicturePairsResponse, TaskScreenshotsResponse, WorkspaceScreenshotsResponse } from '../features/screenshots';
import type { ExecutiveSummaryResponse } from '../features/summary';
import type {
  AgentWorkSummary,
  AgentWorkDetail,
  SessionEventsResponse,
} from '../features/session-events';
import type { TaskPlanView } from '../features/plan-strip/plan.model';
import type { RegressionRadarResult } from '../features/regression-radar';
import { ErrorDialogService } from './error-dialog.service';
import { ShellAccessService } from './shell-access.service';
import { JobsHubClient } from './jobs-hub-client.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import type {
  ProjectDeploymentSummary,
  ProjectEnvironments,
  CompiledDeploymentPrompt,
  ProjectThroughputSummary,
  ProjectVisualEvidenceItem,
  ProjectVisualEvidenceQueue,
} from '../models/project-overview.model';

/** One row in the code-review list endpoint response (see backend `CodeReviewListEntry`). */
export interface CodeReviewListEntry {
  fileName: string;
  verdict: string;
  /**
   * Quality grade `A`/`B`/`C`/`D` from the automatic grade pass; null for the
   * older user-triggered verdict reviews that carry no grade. Mirrors backend
   * `CodeReviewListEntry.Grade` (already serialised over the wire).
   */
  grade?: string | null;
  summary: string;
  model: string;
  cliType: string;
  thinkingLevel?: string | null;
  commit?: string | null;
  runAt: string;
  inputTokens?: number;
  outputTokens?: number;
  cacheReadTokens?: number;
  cacheCreationTokens?: number;
  totalTokens?: number;
  estimatedApiCostUsd?: number;
  priceKnown?: boolean;
  generation?: FileGenerationMeta | null;
  councilReaction?: CouncilReviewReaction | null;
}

export interface CouncilFindingAssessment {
  finding: string;
  action: CouncilFindingAction;
  reason: string;
}

export interface CouncilReviewReaction {
  createdAt: string;
  reviewFileName: string;
  grade: string;
  disposition: CouncilReactionDisposition;
  summary: string;
  assessments: CouncilFindingAssessment[];
  startsNewRound: boolean;
  targetJobId?: string | null;
  targetRunAttempt?: number | null;
}

/**
 * Reply from `GET /api/tasks/{id}/git/file` (and the commit-scoped variant).
 * `content` is the file's UTF-8 text; `isBinary` is true for a NUL-containing
 * blob, in which case `content` is empty and the pane declines to preview it.
 */
export interface GitFileContentResponse {
  content: string;
  isBinary: boolean;
}

/** Reply from `GET /api/tasks/code-review/defaults` (see backend `CodeReviewDefaultsResponse`). */
export interface CodeReviewDefaults {
  cliType: string;
  model: string;
}

/** Reply from `POST /api/tasks/{id}/code-review` (see backend `CodeReviewStepEndpointResponse`). */
export interface CodeReviewRunResponse {
  fileName: string;
  verdict: string;
  summary: string;
  model: string;
  cliType: string;
  thinkingLevel?: string | null;
  commit?: string | null;
  concernTagId?: string | null;
  durationMs: number;
  startedAt: string;
  grade?: string | null;
}

/** Reply from the accepted-delivery integration recovery action. */
export interface IntegrationRecoveryResponse {
  status: 'queued';
  mode: 'steer';
  targetState: string;
  position: number;
  deliveryRef: string;
  resultSha: string;
  integrationBranch: string;
}

/**
 * AGT-2824 - reply from the gate-environment integration retry. The delivery
 * SHA is unchanged and its passed review is reused, so `reviewReused` is always
 * true: no review slot is spent by this action.
 */
export interface IntegrationRetryResponse {
  status: 'integrated' | 'failed' | 'queued';
  reason: string;
  outcome: string | null;
  /** Ladder rung this replay spent; 0 for an operator replay, which restarts the ladder. */
  rung: number;
  deliverySha: string | null;
  integrationBranch: string | null;
  reviewReused: boolean;
  /** Lane the card moved to after an integrated replay of an Escalated card (AGT-3810). */
  movedTo?: string | null;
}

type LaneKey = keyof GroupedJobs;

interface OptimisticMove {
  fromLane: LaneKey;
  toLane: LaneKey;
  original: TaskInfo;
  index: number;
  movedCard: TaskInfo;
}

/**
 * A per-task change for resource caches. Row events (`upserted`, a pushed
 * `deleted`, `snapshot`) are published after the board store has applied
 * them. Own mutation replies (`mutated`, a replied `deleted`) are published
 * when the reply lands; the store converges through the push that follows.
 * `moved`, `bulk` and `reconnected` announce a change the store is about to
 * reconcile with a grouped read.
 */
export type TaskStoreEvent =
  | { kind: 'upserted'; info: TaskInfo }
  /** `taskKey` is null when the caller named only the id and it is ambiguous. */
  | { kind: 'deleted'; id: string; taskKey: string | null }
  | { kind: 'moved'; id: string }
  /** A successful own mutation reply; `lane` is set when the reply implies it. */
  | { kind: 'mutated'; id: string; watchPath?: string; lane?: string }
  | { kind: 'bulk' }
  | { kind: 'reconnected' }
  | { kind: 'snapshot' };
const EMPTY_ARCHIVE: TaskInfo[] = [];

/** What the clients read of one project in `GET /api/projects/settings`. */
export interface ProjectSettingsEntry {
  autoCommit: boolean;
  crashRecoveryEnabled: boolean;
  autoPushStrategy: 'never' | 'on-completed' | 'always-immediate';
  integrationBranch?: string | null;
  runnerMode: string | null;
  pickupMode: 'auto' | 'manual' | 'paused';
  executionLocation: string;
  orchestratorModel: string | null;
  buildProfilePickupAllowed?: boolean;
  buildProfile?: { status?: string | null } | null;
  // F35: resolved per-lane sort strategy map (every lane key present).
  laneSortStrategies?: Record<string, string>;
  pipelineSteps?: Record<string, PipelineStepSetting>;
  pipelineStepOrder?: string[];
  pipelineStepsByType?: Record<string, Record<string, PipelineStepSetting>>;
  pipelineStepOrderByType?: Record<string, string[]>;
  // Per-CLI effective permission mode (YOLO default), one entry per CLI.
  cliModes?: Record<string, { mode: string; source: string; args: string[] }>;
}

/** Select only lanes, including when the Task Server sends a generatedAt timestamp. */
function boardLanes(snapshot: Partial<GroupedJobs>): GroupedJobs {
  return {
    backlog: snapshot.backlog ?? [],
    preparation: snapshot.preparation ?? [],
    orchestratorPrep: snapshot.orchestratorPrep ?? [],
    ready: snapshot.ready ?? [],
    progress: snapshot.progress ?? [],
    failedPickup: snapshot.failedPickup ?? [],
    codeNotComplete: snapshot.codeNotComplete ?? [],
    review: snapshot.review ?? [],
    autoReview: snapshot.autoReview ?? [],
    humanReview: snapshot.humanReview ?? [],
    escalated: snapshot.escalated ?? [],
    completed: snapshot.completed ?? [],
    archive: snapshot.archive?.length ? snapshot.archive : EMPTY_ARCHIVE,
  };
}

/**
 * Build the flat signal from the same lane snapshot so one refresh cannot
 * launch two equivalent backend enrichment pipelines. The legacy `review` lane aliases
 * `autoReview`, hence the identity-based de-duplication.
 *
 * Board cards leave out `taskKey` when it is `{watchPath}::{id}` (the
 * backend's TaskIdentity.CreateKey); it is restored here on the freshly
 * parsed cards, which both the grouped and the flat signal share, so every
 * consumer still reads it. The other values a card leaves out because a
 * reader can restore them are restored in the same pass
 * (`restoreBoardCardDefaults`).
 */
function uniqueJobsFromGrouped(grouped: GroupedJobs): TaskInfo[] {
  const seen = new Set<string>();
  const jobs: TaskInfo[] = [];
  for (const lane of Object.values(grouped)) {
    for (const job of lane ?? []) {
      job.taskKey ||= `${job.watchPath}::${job.id}`;
      restoreBoardCardDefaults(job);
      const key = job.taskKey;
      if (seen.has(key)) continue;
      seen.add(key);
      jobs.push(job);
    }
  }
  return jobs;
}

/**
 * Board cards omit a token total that equals the sum of its four counters,
 * `allModelsPriced: true`, false merge flags and `resolved: true` on waits-on
 * edges. Restoring them keeps every consumer, including a detail painted
 * from the clicked card before its own resources load, on the full shape.
 */
export function restoreBoardCardDefaults(job: TaskInfo): void {
  // Older compact completed-card responses used a boolean at this key.
  if (job.summary != null && typeof job.summary !== 'string') job.summary = null;
  const tokens = job.tokenSummary;
  if (tokens) {
    tokens.totalTokens ??= (tokens.inputTokens ?? 0) + (tokens.outputTokens ?? 0)
      + (tokens.cacheReadTokens ?? 0) + (tokens.cacheCreationTokens ?? 0);
    tokens.allModelsPriced ??= true;
  }
  if (job.mergeSignal) {
    job.mergeSignal.inIntegration ??= false;
    job.mergeSignal.inRelease ??= false;
  }
  for (const item of job.waitsOn?.items ?? []) item.resolved ??= true;
}

/**
 * `{projectId}` segment of the versioned task routes
 * (`/api/v1/projects/{projectId}/tasks/{taskId}`) when a call knows only the
 * task id and its watch path. The Task Server resolves the task by id alone
 * (`TaskServerStore.UnscopedProjectToken`); OrchestratorApi resolves it from
 * the `watchPath` query as before (`StudioV1LegacyRouteAlias`).
 */
export const UNSCOPED_TASK_PROJECT = '-';

export type TeamQuestionCommand =
  | { text: string; navigationContext?: import('../features/orchestrator').ChatNavigationContext | null }
  | { questionId: string; askInstanceId: string }
  | { questionId: string; stop: true };

export interface TeamQuestion {
  id: string;
  text: string;
  running: boolean;
  answers: {
    member?: { instanceId: string; name: string; role: string; portraitUrl?: string | null } | null;
    status: 'waiting' | 'running' | 'completed' | 'failed' | 'stopped' | 'skipped';
    reason?: string | null;
    text?: string | null;
    mark?: OrchestratorChatTurn['mark'];
  }[];
}

/**
 * Turn an orchestrator context key (`project:<PROJ>` or `task:<PROJ>/<KEY>`,
 * mirroring the backend `OrchestratorContextKey`) into the URL path segment(s)
 * for the `/api/runner/{contextKey}/orchestrator-chat` route. Each id part is
 * URL-encoded on its own so a project name with spaces stays valid while the
 * literal `task:`/`project:` prefix and the `<proj>/<key>` slash — which the
 * backend routes match structurally — are preserved. Unrecognized shapes fall
 * back to encoding the whole key as one segment.
 */
export function orchestratorContextChatSegment(contextKey: string): string {
  const taskPrefix = 'task:';
  const workbenchPrefix = 'workbench:';
  const projectPrefix = 'project:';
  if (contextKey.startsWith(taskPrefix)) {
    const rest = contextKey.slice(taskPrefix.length);
    const slash = rest.indexOf('/');
    if (slash >= 0) {
      const proj = rest.slice(0, slash);
      const key = rest.slice(slash + 1);
      return `task:${encodeURIComponent(proj)}/${encodeURIComponent(key)}`;
    }
  } else if (contextKey.startsWith(workbenchPrefix)) {
    const rest = contextKey.slice(workbenchPrefix.length);
    const slash = rest.indexOf('/');
    if (slash >= 0) {
      const proj = rest.slice(0, slash);
      const key = rest.slice(slash + 1);
      return `workbench:${encodeURIComponent(proj)}/${encodeURIComponent(key)}`;
    }
  } else if (contextKey.startsWith(projectPrefix)) {
    return `project:${encodeURIComponent(contextKey.slice(projectPrefix.length))}`;
  }
  return encodeURIComponent(contextKey);
}

/**
 * Split an orchestrator context key into the parts its digest route carries:
 * `global`, `project:<PROJ>`, `task:<PROJ>/<KEY>` or `workbench:<PROJ>/<KEY>`.
 * Any other shape (including a missing `/<KEY>`) has no digest route.
 */
function orchestratorDigestContext(
  contextKey: string,
): { kind: 'global' | 'project' | 'task' | 'workbench'; projectId: string; key: string } | null {
  if (contextKey === 'global') return { kind: 'global', projectId: '', key: '' };
  const colon = contextKey.indexOf(':');
  const kind = contextKey.slice(0, colon);
  const rest = contextKey.slice(colon + 1);
  if (colon < 0 || !rest) return null;
  if (kind === 'project') return rest.includes('/') ? null : { kind, projectId: rest, key: '' };
  if (kind !== 'task' && kind !== 'workbench') return null;
  const slash = rest.indexOf('/');
  if (slash <= 0 || slash === rest.length - 1) return null;
  return { kind, projectId: rest.slice(0, slash), key: rest.slice(slash + 1) };
}

/**
 * A context key no digest route accepts fails locally with the backend's own
 * 400 wording, so the digest panel shows its "context no longer available"
 * hint instead of sending an unroutable request.
 */
function invalidOrchestratorContextKey<T>(): Observable<T> {
  return throwError(() => new HttpErrorResponse({
    status: 400,
    statusText: 'Bad Request',
    error: { error: 'Invalid orchestrator context key.' },
  }));
}

/** Answer of the Human Review decision routes (AGT-3670). */
export interface HumanReviewDecisionResponse {
  decision: 'accept' | 'send-back';
  state: string;
  /** For a send back: whether the follow-up is queued or only saved. */
  followUp?: string | null;
}

class RefreshQueue {
  private inFlight = false;
  // Null means no trailing read. A foreground request takes precedence.
  private queuedSilent: boolean | null = null;

  tryStart(silent: boolean): boolean {
    if (this.inFlight) {
      this.queuedSilent = (this.queuedSilent ?? true) && silent;
      return false;
    }

    this.inFlight = true;
    return true;
  }

  finish(): boolean | null {
    const queuedSilent = this.queuedSilent;
    this.inFlight = false;
    this.queuedSilent = null;
    return queuedSilent;
  }
}

/** AGT-4727: effective brief check setting of a project (backend `BriefCheckSettingsResponse`). */
export interface BriefCheckSettings {
  enabled: boolean;
  cliType: string;
  model: string;
  thinkingLevel: string;
  configured: {
    enabled?: boolean | null;
    cliType?: string | null;
    model?: string | null;
    thinkingLevel?: string | null;
  } | null;
}

/** What a successful move answers; `message` says what the move could not do. */
interface MoveAnswer { message?: string }

@Injectable({ providedIn: 'root' })
export class TaskService {
  private readonly session = inject(AuthSessionState);
  readonly standaloneRegistry = computed(() => this.session.status()?.standaloneTaskServer === true);
  private readonly shellAccess = inject(ShellAccessService);
  private http = inject(HttpClient);
  private errorDialog = inject(ErrorDialogService);
  private jobsHub = inject(JobsHubClient);
  private readonly projectSettings = inject(ProjectSettingsReads);
  private readonly notifications = inject(NotificationService);

  private readonly baseUrl = '/api';

  private taskV1Url(jobId: string, projectId = UNSCOPED_TASK_PROJECT): string {
    return `/api/v1/projects/${encodeURIComponent(projectId)}/tasks/${encodeURIComponent(jobId)}`;
  }

  private liveUpdateTimer: ReturnType<typeof setInterval> | null = null;
  private pushRefreshHandle: ReturnType<typeof setTimeout> | null = null;
  private readonly groupedRefreshQueue = new RefreshQueue();
  private boardRevision = 0;
  /**
   * AGT-2703: validator of the board snapshot currently held in `grouped`.
   * Sent back as `If-None-Match` so an unchanged board answers 304 with an
   * empty body instead of re-sending the measured ~1.9 MB payload. Cleared
   * when a response is rejected or a push changes the board, so the tag never
   * claims we hold a snapshot we did not keep.
   */
  private groupedETag: string | null = null;
  private readonly runnerRefreshQueue = new RefreshQueue();

  // Push (SignalR `/hubs/v1/studio`) is the primary update path. The poll is
  // demoted to a slow heartbeat that reconciles drift and backs up the socket
  // when it is down — 30 s keeps server load low while staying inside the
  // documented 30-60 s fallback window.
  private static readonly HEARTBEAT_MS = 30000;
  // A single mutation can fan out a burst of pushes (a bulk reorder, or a
  // move that also re-stamps siblings). Coalesce them into one silent re-pull,
  // still far under the 1 s cross-tab budget.
  private static readonly PUSH_DEBOUNCE_MS = 120;
  /** A first connect this soon after the board answered does not read it again. */
  private static readonly FIRST_CONNECT_MS = 10_000;
  private hubConnected = false;

  /** True while the job-events socket is connected (diagnostics / e2e). */
  readonly pushConnected = this.jobsHub.connected;

  private readonly taskEventSubject = new Subject<TaskStoreEvent>();
  /**
   * Per-task changes the board store has applied: pushed rows, deletes, moves,
   * a reconnect resync and each accepted grouped snapshot. Resource caches
   * (the task core cache) subscribe so they can revalidate exactly the task
   * that changed instead of discarding everything on a global generation.
   */
  readonly taskEvents = this.taskEventSubject.asObservable();

  /** Publish a successful mutation reply for one task (see `taskEvents`). */
  private afterMutation<T>(id: string, watchPath?: string, lane?: string) {
    return tap<T>({ next: () => this.taskEventSubject.next({ kind: 'mutated', id, watchPath, lane }) });
  }

  /**
   * Publish a successful delete or project change. Without a watch path the
   * task is resolved from the board by id; an id held by two projects stays
   * unresolved (`taskKey: null`) so no other project's entry is evicted.
   */
  private afterRemoval<T>(id: string, watchPath?: string) {
    return tap<T>({ next: () => {
      const matches = watchPath ? [] : this.jobs().filter((job) => job.id === id);
      const taskKey = watchPath ? `${watchPath}::${id}` : matches.length === 1 ? matches[0].taskKey : null;
      this.taskEventSubject.next({ kind: 'deleted', id, taskKey });
    } });
  }

  /**
   * AGT-2726 — the background Git-index freshness stamp folded into the last
   * `/api/tasks/grouped` response: the oldest `gitStateAt` among the
   * repositories represented on the board, and whether any of them is
   * currently unindexed or mid-refresh. The board shows this quietly next to
   * the lanes; it never gates rendering on it.
   */
  readonly gitStateAt = signal<string | null>(null);
  readonly gitStateStale = signal(false);

  // Eventual-consistency layer for drag/drop. The user-visible reorder
  // happens locally before the backend confirms (the previous round-trip
  // wait felt laggy and made consecutive drags clobber each other when a
  // silent poll resolved between drops). Three guards work together:
  //
  // - `mutationVersion` bumps on every optimistic edit. Silent polls
  //   captured the version at request start; if it has changed by the
  //   time the response arrives, we discard the response.
  // - `pendingPersistCount` counts in-flight POSTs (reorder/move). While
  //   non-zero, silent polls are rejected unconditionally — the backend
  //   has not yet seen the user's last action, so anything it returns is
  //   stale relative to the optimistic UI.
  // - `pendingGroupedSuppressUntil` extends the rejection window past the
  //   last POST response so the on-disk rewrite (`job.json` files) has
  //   time to materialise into the next /api/tasks/grouped snapshot.
  private mutationVersion = 0;
  private pendingPersistCount = 0;
  private pendingGroupedSuppressUntil = 0;
  private static readonly OPTIMISTIC_GRACE_MS = 1500;

  /** Caller invokes when sending a reorder/move POST, then again when the POST resolves. */
  beginOptimisticPersist(): void {
    this.pendingPersistCount++;
  }
  endOptimisticPersist(): void {
    if (this.pendingPersistCount > 0) this.pendingPersistCount--;
    this.pendingGroupedSuppressUntil = Date.now() + TaskService.OPTIMISTIC_GRACE_MS;
  }

  readonly jobs = signal<TaskInfo[]>([]);
  private readonly publishedBoardWindow = signal<{
    laneTotals?: GroupedJobsResponse['laneTotals'];
    laneReferences?: GroupedJobsResponse['laneReferences'];
    loaded?: GroupedJobs;
  }>({});
  readonly boardWindow = computed(() => {
    const { laneTotals, laneReferences, loaded } = this.publishedBoardWindow();
    if (!laneTotals || !loaded) return { laneTotals, laneReferences };

    // Preserve immediate counts when a visible card moves or is deleted before
    // the next server snapshot. The unseen portion stays in the server total.
    const current = this.grouped();
    const adjusted = { ...laneTotals };
    for (const lane of Object.keys(laneTotals) as LaneKey[]) {
      adjusted[lane] = (laneTotals[lane] ?? 0) + current[lane].length - loaded[lane].length;
    }
    return { laneTotals: adjusted, laneReferences };
  });
  private readonly boardPages = signal<Partial<Record<keyof GroupedJobs, number>>>({});
  readonly loadingBoardPages = signal(false);
  private requestedBoardPages = this.boardPages();

  readonly grouped = signal<GroupedJobs>(boardLanes({}));
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);
  /** Whether `grouped` and `jobs` come from an answer (AGT-5403); an empty board before that says nothing. */
  readonly boardRead = new ReadStatus(() => this.refresh(true));
  readonly runnerStatus = signal<RunnerStatus>({ projects: {} });
  /** The same for `runnerStatus`. */
  readonly runnerRead = new ReadStatus(() => this.refreshRunnerStatus(true));

  /**
   * F35: resolved per-lane sort strategy for every project, keyed
   * `projectName -> laneKey -> strategyId`. The board reads this to render
   * the lane-header indicator and to gate drag-reorder (manual only).
   * Refreshed on a slow cadence — sort strategy is a rarely-changed
   * project setting, so polling it at the 2 s board cadence would be waste.
   */
  readonly laneSortStrategies = signal<Record<string, Record<string, string>>>({});
  readonly projectPickupModes = signal<Record<string, 'auto' | 'manual' | 'paused'>>({});
  private projectPickupModeRevision = 0;
  private laneSortStrategyTick = 0;

  private readonly slim = signal(false);
  /** True while the feed holds the slim board of a page without cards (AGT-5641). */
  readonly slimBoard = this.slim.asReadonly();
  /** The next read asks for every card, because the page filters them. */
  private wholeBoardNext = false;
  private readonly wholeBoardRead = new Subject<{ grouped: GroupedJobs } | { error: unknown }>();
  private readonly whole = signal(false);
  /** True while `grouped` came from a read of every card, so nothing is held back. */
  readonly wholeBoard = this.whole.asReadonly();

  /** A page without cards: the feed carries what the shell counts and the Decisions rows show. */
  readSlimBoard(): void {
    if (this.boardRead.loadedAt() === null) this.slim.set(true);
    this.refresh();
  }

  /** The cards come once the caller knows what to read; the runner status does not wait. */
  expectBoardCards(): void {
    this.loading.set(true);
    if (this.shellAccess.operator()) this.refreshRunnerStatus();
  }

  /** A page with cards; `whole` when a filter needs the cards beyond the first page of each lane. */
  readBoardCards(whole: boolean): void {
    const fromSlim = this.slim();
    this.slim.set(false);
    this.wholeBoardNext = whole;
    this.refresh();
    if (fromSlim) this.refreshLaneSortStrategies();
  }

  /** Re-read slow-moving project settings used by the board. A page without cards does not need them. */
  refreshLaneSortStrategies(): void {
    if (!this.shellAccess.operator() || this.slim()) return;
    const pickupModeRevision = this.projectPickupModeRevision;
    this.http.get<Record<string, { laneSortStrategies?: Record<string, string>; pickupMode?: 'auto' | 'manual' | 'paused' }>>(
      `${this.baseUrl}/projects/settings`, { params: { view: 'board' } },
    ).subscribe({
      next: (all) => {
        const map: Record<string, Record<string, string>> = {};
        const pickupModes: Record<string, 'auto' | 'manual' | 'paused'> = {};
        for (const [project, s] of Object.entries(all)) {
          if (s.laneSortStrategies) map[project] = s.laneSortStrategies;
          if (s.pickupMode) pickupModes[project] = s.pickupMode;
        }
        this.laneSortStrategies.set(map);
        if (pickupModeRevision === this.projectPickupModeRevision) this.projectPickupModes.set(pickupModes);
      },
      // A settings-fetch failure must not surface a dialog — the board still
      // renders fine without strategy indicators; they just fall back.
      error: () => undefined,
    });
  }

  refresh(silent = false): void {
    if (!silent) {
      this.loading.set(true);
      this.error.set(null);
    }

    this.refreshGrouped(silent);
    if (this.shellAccess.operator()) this.refreshRunnerStatus(silent);
  }

  /** Expand just this lane in the next coherent, conditional board snapshot. */
  showMoreBoardLane(lane: keyof GroupedJobs): void {
    if (this.loadingBoardPages()) return;
    this.requestedBoardPages = {
      ...this.boardPages(), [lane]: (this.boardPages()[lane] ?? 0) + 1,
    };
    this.loadingBoardPages.set(true);
    this.refreshGrouped(false);
  }

  /** Every card. The first read of a filtered board already asks for them, so it is not repeated. */
  getFullBoard(): Observable<GroupedJobs> {
    if (this.whole()) return of(this.grouped());
    if (this.wholeBoardNext) return this.wholeBoardRead.pipe(take(1), map(answer => {
      if ('error' in answer) throw answer.error;
      return answer.grouped;
    }));
    return this.readBoard(new HttpParams().set('full', true)).pipe(map(body => {
      const grouped = boardLanes(body);
      uniqueJobsFromGrouped(grouped);
      return grouped;
    }));
  }

  getBoardCards(references: readonly BoardCardReference[]): Observable<TaskInfo[]> {
    const params = new HttpParams().appendAll({ card: references.map(boardCardReferenceKey) });
    return this.readBoard(params).pipe(map(body => uniqueJobsFromGrouped(boardLanes(body))));
  }

  private readBoard(params: HttpParams): Observable<GroupedJobsResponse> {
    return this.http.get<GroupedJobsResponse>('/api/v1/studio/board', {
      params: params.set('includeLegacyReviewLane', false),
    });
  }

  /**
   * Keep the board snapshot single-flight. A slow poll and concurrent runner
   * or SignalR refresh requests share one trailing read.
   */
  private refreshGrouped(silent: boolean, allowPushRetry = true): void {
    if (!this.groupedRefreshQueue.tryStart(silent)) return;

    const pages = this.requestedBoardPages;
    const slim = this.slim();
    const whole = !slim && this.wholeBoardNext;
    const expands = Object.entries(pages).map(([lane, count]) => `${lane}:${count}`).join(',');
    let params = new HttpParams().set('includeLegacyReviewLane', false);
    if (slim) params = params.set('view', 'brief');
    else if (whole) params = params.set('full', true);
    else if (expands) params = params.set('expand', expands);
    const revisionAtStart = this.boardRevision;
    const versionAtStart = this.mutationVersion;
    let retryAfterPushRace = false;
    const rejectRacedSnapshot = () => {
      if (this.boardRevision === revisionAtStart) return false;
      // The push invalidated the validator. Retry once, then let the next
      // independently triggered refresh reconcile if pushes raced both reads.
      retryAfterPushRace = allowPushRetry;
      return true;
    };
    const acceptOptimisticTarget = () => {
      if (!silent) return true;
      if (this.mutationVersion !== versionAtStart) return false;
      if (this.pendingPersistCount > 0) return false;
      if (Date.now() < this.pendingGroupedSuppressUntil) return false;
      return true;
    };

    // Conditional poll (AGT-2703). `includeLegacyReviewLane=false` declares that
    // this client knows the ADR-0025 lane names, so the backend stops appending
    // the duplicate copy of the auto-review lane that only exists for
    // pre-ADR-0025 clients. The tag is only ever offered when we still hold the
    // matching snapshot.
    const headers = this.groupedETag
      ? new HttpHeaders({ 'If-None-Match': this.groupedETag })
      : undefined;

    this.http.get<GroupedJobsResponse>('/api/v1/studio/board', {
      headers,
      params,
      observe: 'response',
    }).pipe(
      finalize(() => this.finishGroupedRefresh(silent, retryAfterPushRace)),
    ).subscribe({
      next: (response) => {
        if (rejectRacedSnapshot()) return;
        const body = response.body;
        if (body && acceptOptimisticTarget()) {
          const grouped = boardLanes(body);
          // Restores each card's taskKey before either signal publishes it.
          const jobs = uniqueJobsFromGrouped(grouped);
          this.grouped.set(grouped);
          this.jobs.set(jobs);
          this.publishedBoardWindow.set({
            laneTotals: body.laneTotals, laneReferences: body.laneReferences, loaded: grouped,
          });
          this.boardPages.set(pages);
          this.gitStateAt.set(body.gitStateAt ?? null);
          this.gitStateStale.set(body.stale ?? false);
          this.groupedETag = response.headers.get('ETag');
          this.boardRead.succeed();
          this.whole.set(whole);
          if (whole) {
            this.wholeBoardNext = false;
            this.wholeBoardRead.next({ grouped });
          }
          this.taskEventSubject.next({ kind: 'snapshot' });
        } else {
          // The optimistic guards discarded this snapshot, so the rendered board
          // no longer corresponds to any tag. Drop it rather than let the next
          // poll claim we hold a payload we threw away.
          this.groupedETag = null;
        }
        if (silent) {
          this.error.set(null);
        }
      },
      error: (err) => {
        // 304 arrives as an error in Angular's HttpClient: the board is
        // unchanged, so the last payload stays exactly as rendered and only the
        // validator is refreshed for the next poll.
        if (err instanceof HttpErrorResponse && err.status === 304) {
          if (rejectRacedSnapshot()) return;
          if (this.groupedETag) this.groupedETag = err.headers.get('ETag') ?? this.groupedETag;
          this.boardRead.succeed();
          if (silent) this.error.set(null);
          return;
        }

        const message =
          err.status === 0
            ? 'Backend not reachable — is the API running on localhost:5030?'
            : err.error?.error || err.message || 'Failed to load jobs';

        this.groupedETag = null;
        this.boardRead.fail();
        if (whole) {
          // The next read is a paged one; a reader of every card asks by itself.
          this.wholeBoardNext = false;
          this.wholeBoardRead.next({ error: err });
        }
        this.error.set(message);
        if (!silent) {
          this.errorDialog.show(err, {
            title: 'Failed to load jobs',
            fallbackMessage: 'Failed to load jobs',
            source: 'Board refresh',
          });
        }
      },
    });
  }

  private finishGroupedRefresh(silent: boolean, retryAfterPushRace: boolean): void {
    const queuedSilent = this.groupedRefreshQueue.finish();
    if (queuedSilent === null && !retryAfterPushRace) {
      this.loading.set(false);
      this.loadingBoardPages.set(false);
      this.requestedBoardPages = this.boardPages();
      return;
    }

    const nextSilent = (queuedSilent ?? true) && (!retryAfterPushRace || silent);
    if (this.pushRefreshHandle) {
      // The trailing board read also covers push hints received before it
      // starts. Preserve the runner part of the debounced refresh.
      clearTimeout(this.pushRefreshHandle);
      this.pushRefreshHandle = null;
      if (this.shellAccess.operator()) this.refreshRunnerStatus(true);
    }
    this.loading.set(!nextSilent);
    this.refreshGrouped(nextSilent, !retryAfterPushRace);
  }

  /**
   * Find the 0-based position of a job within the lane that currently
   * owns it in the local `grouped` snapshot. Returns -1 when the job is
   * not in any known lane (e.g. an external reshuffle dropped it between
   * the caller's read and this lookup). Used by the undo flow to capture
   * "where did this card sit before I moved it" so the revert can put it
   * back at the same slot via `moveJob(..., targetIndex)`.
   */
  /** Current board order of one lane, as painted (optimistic moves included). */
  laneJobs(state: string): readonly TaskInfo[] {
    const lane = STATE_TO_LANE[state];
    return lane ? this.grouped()[lane] ?? [] : [];
  }

  findLaneIndex(jobId: string, watchPath: string, state: string): number {
    const lane = STATE_TO_LANE[state];
    if (!lane) return -1;
    const list = this.grouped()[lane] ?? [];
    return list.findIndex((j) => j.id === jobId && j.watchPath === watchPath);
  }

  /**
   * Apply a within-lane reorder to the local `grouped` signal immediately,
   * before the backend confirms. Idempotent: missing keys are dropped and
   * the existing lane order is preserved for any job not present in the
   * supplied list. Returns the previous lane snapshot so callers can roll
   * back on a failed POST.
   */
  applyOptimisticReorder(
    state: string,
    orderedKeys: { jobId: string; watchPath: string }[],
  ): TaskInfo[] | null {
    const lane = STATE_TO_LANE[state];
    if (!lane) return null;
    const current = this.grouped();
    const before = current[lane] ?? [];
    const byKey = new Map(before.map((j) => [`${j.watchPath}::${j.id}`, j]));
    const reordered: TaskInfo[] = [];
    const seen = new Set<string>();
    for (const k of orderedKeys) {
      const key = `${k.watchPath}::${k.jobId}`;
      const job = byKey.get(key);
      if (job && !seen.has(key)) {
        reordered.push(job);
        seen.add(key);
      }
    }
    // Preserve any lane members the caller didn't mention (defensive — e2e
    // happens in narrow trios, but production lanes can drift).
    for (const j of before) {
      const key = `${j.watchPath}::${j.id}`;
      if (!seen.has(key)) reordered.push(j);
    }
    this.grouped.set({ ...current, [lane]: reordered });
    this.mutationVersion++;
    this.pendingGroupedSuppressUntil = Date.now() + TaskService.OPTIMISTIC_GRACE_MS;
    return before;
  }

  /**
   * Apply a cross-lane move to the local `grouped` signal immediately.
   * When `insertAt` is provided, the card lands at that 0-based slot in
   * the target lane; otherwise it appends at the bottom. The slot path
   * matches the drag-and-drop drop-position contract: the backend
   * rewrites every sibling's `order` field so the resulting position is
   * stable across silent polls.
   */
  applyOptimisticMove(
    jobId: string,
    watchPath: string,
    targetState: string,
    insertAt?: number,
  ): OptimisticMove | null {
    const toLane = STATE_TO_LANE[targetState];
    if (!toLane) return null;
    const current = this.grouped();
    const key = `${watchPath}::${jobId}`;
    let fromLane: LaneKey | null = null;
    let moving: TaskInfo | null = null;
    for (const k of Object.keys(current) as LaneKey[]) {
      const found = (current[k] ?? []).find((j) => `${j.watchPath}::${j.id}` === key);
      if (found) {
        fromLane = k;
        moving = found;
        break;
      }
    }
    if (!fromLane || !moving) return null;
    // Same-lane "move" is a no-op at the data layer: the previous shape
    // filtered the card out of `fromLane` and then aliased `toLane` to the
    // already-filtered array, so the card vanished from its lane until the
    // next poll repainted. Bail out here so the column-level drop handler
    // (which used to fall into this path when a card was released over a
    // sibling card instead of a drop-zone) cannot make the card disappear,
    // even if a future caller forgets the sourceState guard.
    if (fromLane === toLane) return null;
    const fromBefore = current[fromLane] ?? [];
    const toBefore = current[toLane] ?? [];
    const next: GroupedJobs = { ...current };
    next[fromLane] = fromBefore.filter((j) => `${j.watchPath}::${j.id}` !== key);
    const movedCard = { ...moving, state: targetState };
    if (typeof insertAt === 'number') {
      const slot = Math.max(0, Math.min(insertAt, toBefore.length));
      next[toLane] = [...toBefore.slice(0, slot), movedCard, ...toBefore.slice(slot)];
    } else {
      next[toLane] = [...toBefore, movedCard];
    }
    this.grouped.set(next);
    this.mutationVersion++;
    this.pendingGroupedSuppressUntil = Date.now() + TaskService.OPTIMISTIC_GRACE_MS;
    return { fromLane, toLane, original: moving, index: fromBefore.indexOf(moving), movedCard };
  }

  /** Roll back a failed optimistic reorder to the captured snapshot. */
  revertOptimisticReorder(state: string, before: TaskInfo[]): void {
    const lane = STATE_TO_LANE[state];
    if (!lane) return;
    const current = this.grouped();
    this.grouped.set({ ...current, [lane]: before });
    this.mutationVersion++;
    this.pendingGroupedSuppressUntil = 0;
  }

  /** Undo only this move. A push or a later move may have replaced the card. */
  revertOptimisticMove(snapshot: OptimisticMove): void {
    const { fromLane, toLane, original, index, movedCard } = snapshot;
    const current = this.grouped();
    if (!current[toLane].includes(movedCard)) return;
    const source = [...current[fromLane]];
    source.splice(index, 0, original);
    this.grouped.set({ ...current, [fromLane]: source, [toLane]: current[toLane].filter(card => card !== movedCard) });
    this.mutationVersion++;
    this.pendingGroupedSuppressUntil = 0;
  }

  private withWatchPath(watchPath?: string): { params?: HttpParams } {
    return watchPath ? { params: new HttpParams().set('watchPath', watchPath) } : {};
  }

  private withWatchPathAndPath(watchPath: string | undefined, path: string): { params: HttpParams } {
    const base = this.withWatchPath(watchPath);
    return { params: (base.params ?? new HttpParams()).set('path', path) };
  }

  private withFileSourceParams(
    watchPath: string | undefined,
    scope: TaskFileSourceScope | undefined,
    extra?: Record<string, string | undefined>,
  ): { params?: HttpParams } {
    let params = this.withWatchPath(watchPath).params ?? new HttpParams();
    if (scope && scope !== 'auto') params = params.set('scope', scope);
    for (const [key, value] of Object.entries(extra ?? {})) {
      if (value) params = params.set(key, value);
    }
    return params.keys().length ? { params } : {};
  }

  private encodeTaskFilePath(path: string): string {
    return path
      .replace(/\\/g, '/')
      .split('/')
      .filter(Boolean)
      .map((segment) => encodeURIComponent(segment))
      .join('/');
  }

  private getUtf8Text(url: string, opts: { params?: HttpParams } = {}) {
    return this.http.get(url, { ...opts, responseType: 'arraybuffer' as const }).pipe(
      map((buffer) => new TextDecoder('utf-8').decode(buffer)),
    );
  }

  /**
   * Bounded task core (AGT-2953). A conditional read: when `etag` names the
   * core the caller still holds, an unchanged task answers 304 with no body.
   * Callers go through `TaskDetailPrefetchService`, which owns the shared
   * cache, coalescing and lookahead cancellation.
   */
  getCore(jobId: string, project: string, etag?: string | null) {
    return this.http.get<TaskCore>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/core`,
      {
        params: new HttpParams().set('project', project),
        headers: etag ? new HttpHeaders({ 'If-None-Match': etag }) : undefined,
        observe: 'response',
      },
    );
  }

  getDetail(jobId: string, watchPath?: string, project?: string, attempt = 0): Observable<TaskDetail> {
    let params = this.withWatchPath(watchPath).params ?? new HttpParams();
    if (project) params = params.set('project', project);
    const projectId = project?.trim() || UNSCOPED_TASK_PROJECT;
    return this.http.get<TaskDetail>(
      this.taskV1Url(jobId, projectId),
      { params, observe: 'response' },
    ).pipe(switchMap(response => response.status === 202
      ? attempt < 20
        ? timer(100 + 50 * attempt)
          .pipe(switchMap(() => this.getDetail(jobId, watchPath, project, attempt + 1)))
        : throwError(() => new Error('Task still warming'))
      : [response.body!]));
  }

  /** Fresh task facts, including the integration verdict used by Human Review. */
  getFreshDetail(jobId: string, project: string, attempt = 0): Observable<TaskDetail> {
    const params = new HttpParams().set('project', project);
    return this.http.get<TaskDetail>(`${this.baseUrl}/tasks/${encodeURIComponent(jobId)}`,
      { params, observe: 'response' }).pipe(switchMap(response => response.status === 202
        ? attempt < 20
          ? timer(100 + 50 * attempt).pipe(switchMap(() => this.getFreshDetail(jobId, project, attempt + 1)))
          : throwError(() => new Error('Task still warming'))
        : [response.body!]));
  }

  /**
   * Additive enrichment resource of one core generation (AGT-2955). A reply
   * for another generation answers 409; see `docs/system/domains/tasks.md`.
   */
  getDetailResource<T>(jobId: string, project: string, coreVersion: string,
    resource: ResourceName, name?: 'prompt' | 'status', evidence = false) {
    let params = new HttpParams().set('project', project).set('generation', coreVersion);
    if (name) params = params.set('name', name);
    if (evidence) params = params.set('evidence', 'true');
    return this.http.get<TaskResource<T>>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/details/${resource}`, { params });
  }

  /**
   * The card's Developer skill receipts (AGT-5262), outside the generation-bound
   * resource set: receipts only grow, so the read is not tied to a painted core.
   */
  getSkillReceipts(jobId: string, project: string): Observable<TaskSkillsData> {
    return this.readCardDetail<TaskSkillsData>(jobId, project, 'skills');
  }

  /** Where the card's change is, how it got there and with which deploy it goes live (AGT-5864). */
  getCardDelivery(jobId: string, project: string): Observable<CardDelivery> {
    return this.readCardDetail<CardDelivery>(jobId, project, 'delivery');
  }

  /** The cards connected with the card, and the cards that changed the same files (AGT-5868). */
  getCardConnections(jobId: string, project: string): Observable<CardConnections> {
    return this.readCardDetail<CardConnections>(jobId, project, 'connections');
  }

  /** One `/details/*` read without a generation; a warming index is asked again for a while. */
  private readCardDetail<T>(jobId: string, project: string, resource: string, attempt = 0): Observable<T> {
    const params = new HttpParams().set('project', project);
    return this.http.get<{ data: T }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/details/${resource}`, { params, observe: 'response' },
    ).pipe(switchMap(response => response.status === 202
      ? attempt < 20
        ? timer(100 + 50 * attempt).pipe(switchMap(() => this.readCardDetail<T>(jobId, project, resource, attempt + 1)))
        : throwError(() => new Error('Task still warming'))
      : [response.body!.data]));
  }

  /** What the card tested (AGT-5863). Git facts that are not stored yet answer 202 and are asked for again. */
  getCardTests(jobId: string, project: string, attempt = 0): Observable<CardTestsView> {
    return this.http.get<CardTestsView>(`${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/tests`,
      { params: new HttpParams().set('project', project), observe: 'response' },
    ).pipe(switchMap(response => response.status === 202
      ? attempt < 30
        ? timer(1000).pipe(switchMap(() => this.getCardTests(jobId, project, attempt + 1)))
        : throwError(() => new Error('Card tests still warming'))
      : [response.body!]));
  }

  /** The short form of the card's brief (AGT-5865). */
  getShortBrief(task: TaskInfo): Observable<ShortBriefResponse> {
    return this.http.get<ShortBriefResponse>(...this.shortBriefAddress(task));
  }

  /** Asks for the missing short brief of a finished card. Repeated requests share one model call. */
  requestShortBrief(task: TaskInfo): Observable<ShortBriefResponse> {
    const [url, options] = this.shortBriefAddress(task);
    return this.http.post<ShortBriefResponse>(url, null, options);
  }

  private shortBriefAddress(task: TaskInfo): [string, { params: HttpParams }] {
    return [`${this.baseUrl}/tasks/${encodeURIComponent(task.id)}/short-brief`,
      { params: new HttpParams().set('watchPath', task.watchPath) }];
  }

  findCommitOwner(sha: string) {
    return this.http.get<{ job: TaskInfo; commit: NonNullable<TaskInfo['commit']> }>(
      `${this.baseUrl}/tasks/commit-owner/${encodeURIComponent(sha)}`);
  }

  /**
   * Resolve a task through the registry-backed project handle. The watch-path
   * request is retained only as a compatibility fallback while callers migrate
   * away from filesystem-addressed task lookups.
   */
  getDetailByProject(jobId: string, project: string, fallbackWatchPath?: string) {
    const projectId = project.trim();
    if (!projectId) return this.getDetail(jobId, fallbackWatchPath);

    const request = this.getDetail(jobId, undefined, projectId);
    return fallbackWatchPath
      ? request.pipe(catchError(() => this.getDetail(jobId, fallbackWatchPath)))
      : request;
  }

  updateState(jobId: string, state: string, watchPath?: string, runIntent: 'revoke' | 'steer' = 'revoke') {
    return this.http.put(
      `${this.taskV1Url(jobId)}/state`,
      { targetState: state, runIntent },
      this.withWatchPath(watchPath),
    );
  }

  moveJob(
    jobId: string,
    targetState: string,
    watchPath?: string,
    targetIndex?: number,
    reason?: string,
    operatorOverride = false,
    runIntent: 'revoke' | 'steer' = 'revoke',
    withdrawFromBatch = false,
    reissueInstructions?: { findings: string[]; note: string },
    expectedSourceState?: string,
  ) {
    const body: {
      targetState: string;
      targetIndex?: number;
      reason?: string;
      operatorOverride?: boolean;
      runIntent: 'revoke' | 'steer';
      withdrawFromBatch?: boolean;
      expectedSourceState?: string;
      reissueInstructions?: { findings: string[]; note: string };
    } = { targetState, runIntent };
    if (typeof targetIndex === 'number') body.targetIndex = targetIndex;
    if (reason?.trim()) body.reason = reason.trim();
    if (operatorOverride) body.operatorOverride = true;
    if (withdrawFromBatch) body.withdrawFromBatch = true;
    if (expectedSourceState) body.expectedSourceState = expectedSourceState;
    if (reissueInstructions) body.reissueInstructions = reissueInstructions;
    return this.http.post(
      `${this.taskV1Url(jobId)}/move`,
      body,
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath, targetState),
      tap(answer => this.showMoveNotice(jobId, (answer as MoveAnswer | null)?.message, watchPath)));
  }

  /**
   * AGT-5487: a move can succeed and still not do what the person expects, for
   * example when the card's delivery is already being merged. The server says
   * so in one sentence. It stays until it is closed, because the detail may
   * already show the next card.
   */
  private showMoveNotice(jobId: string, message?: string, watchPath?: string): void {
    if (!message) return;
    const card = this.jobs().find(job => job.id === jobId && (!watchPath || job.watchPath === watchPath));
    this.notifications.notify({
      kind: 'warning', title: card?.key || jobId, message, position: 'bottom-right',
    });
  }

  /**
   * AGT-4743: the Owner confirms an operator's archive request. The card's
   * delivery is not integrated, so this is an archive override with a reason;
   * the server refuses it to anyone without project.cards.override.
   */
  archiveWithOverride(jobId: string, reason: string, watchPath?: string) {
    return this.http.post(
      `${this.taskV1Url(jobId)}/move`,
      { targetState: TaskState.Archive, archiveOverride: true, reason },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath, TaskState.Archive),
      tap(answer => this.showMoveNotice(jobId, (answer as MoveAnswer | null)?.message, watchPath)));
  }

  reviewContentAgainstCurrentBrief(jobId: string, watchPath?: string) {
    return this.http.post<{ reviewAttemptId: string; briefVersion: string }>(
      `${this.taskV1Url(jobId)}/content-review`, {}, this.withWatchPath(watchPath),
    );
  }

  /**
   * AGT-3845: review every aspect of the same delivery again, on the build
   * the review hosts run now. For a card a non-Stable review host graded.
   */
  reviewAgainOnCurrentBuild(jobId: string, watchPath?: string) {
    const params = (this.withWatchPath(watchPath).params ?? new HttpParams()).set('scope', 'full');
    return this.http.post<{ reviewAttemptId: string; briefVersion: string }>(
      `${this.taskV1Url(jobId)}/content-review`, {}, { params },
    );
  }

  getBriefDifference(jobId: string, watchPath?: string) {
    return this.http.get<{ fromVersion: string; toVersion: string; before: string; after: string }>(
      `${this.taskV1Url(jobId)}/brief-difference`, this.withWatchPath(watchPath),
    );
  }

  decideOlderBriefDelivery(jobId: string, decision: 'accept' | 'starting-point' | 'discard', watchPath?: string) {
    return this.http.post(
      `${this.taskV1Url(jobId)}/older-brief-delivery/decision`,
      { decision },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  /** AGT-4727: the effective brief check setting of a project and its stored override. */
  getBriefCheckSettings(projectName: string) {
    return this.http.get<BriefCheckSettings>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/brief-check`);
  }

  /** AGT-4727: store the brief check setting; null fields use the defaults. */
  setBriefCheckSettings(projectName: string, setting: NonNullable<BriefCheckSettings['configured']>) {
    return this.http.put<BriefCheckSettings>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/brief-check`, setting);
  }

  /** AGT-4727: run a card despite its brief check findings; owner or operator only. */
  runDespiteBriefCheck(jobId: string, reason?: string, watchPath?: string) {
    return this.http.post<{ briefCheck: BriefCheckRecord | null }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/brief-check/run-anyway`,
      { reason: reason ?? null },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  disagreeWithCardSteward(jobId: string, reason: string, watchPath?: string) {
    return this.http.post<{ briefCheck: BriefCheckRecord | null }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/brief-check/disagree`,
      { reason },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  /** AGT-4727: exempt a card from the brief check; owner or operator only. */
  skipBriefCheck(jobId: string, reason?: string, watchPath?: string) {
    return this.http.post<{ briefCheck: BriefCheckRecord | null }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/brief-check/skip`,
      { reason: reason ?? null },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  /** Queue independent task moves and return the server-side job handle. */
  startBatchMove(items: readonly BatchMoveItemInput[]) {
    return this.http.post<BatchMoveJobResponse>(
      `${this.baseUrl}/tasks/batch-move`,
      { items: items.map((item) => ({ ...item, runIntent: item.runIntent ?? 'revoke' })) },
    );
  }

  /** Read the latest per-item progress for a queued batch move. */
  getBatchMove(batchId: string) {
    return this.http.get<BatchMoveJobResponse>(
      `${this.baseUrl}/tasks/batch-move/${encodeURIComponent(batchId)}`,
    );
  }

  /**
   * Queue a focused steer round after an accepted remote delivery conflicted
   * with the integration branch. The backend validates the recorded conflict
   * and fenced delivery before moving the task back to Ready.
   */
  queueIntegrationRecovery(jobId: string, watchPath?: string) {
    return this.http.post<IntegrationRecoveryResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/integration/rebase`,
      null,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * AGT-2824 - replay the integration of a delivery whose merge gate failed on
   * the gate environment. The backend reuses the review that already passed for
   * the unchanged delivery SHA, so this costs no review round; it also restarts
   * the bounded automatic ladder for a card that has parked.
   */
  retryIntegration(jobId: string, watchPath?: string) {
    return this.http.post<IntegrationRetryResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/integration/retry`,
      null,
      this.withWatchPath(watchPath),
    );
  }

  /** Ask the orchestrator to extend the same card with its recorded failure evidence. */
  continueFromFailure(jobId: string, watchPath?: string) {
    return this.http.post<{ status: 'started' | 'queued' | 'saved'; stage: string; taskKey: string; savedReason: string | null }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/failure/continue`,
      {},
      this.withWatchPath(watchPath),
    );
  }

  /** AGT-3582: whether the card has a delivery failure to continue, by the POST's own guard. */
  checkFailureContinuation(jobId: string, watchPath?: string) {
    return this.http.get<FailureContinuationCheck>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/failure/continue`,
      this.withWatchPath(watchPath),
    );
  }

  /** AGT-3582: the run base a continue round would start from, read only; null keeps today's checkout. */
  getContinueRoundBase(jobId: string, watchPath?: string) {
    return this.http.get<{ base: ContinueRoundBase | null }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/continue/base`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * ASS-1727 — page the terminal Archive lane. The board `grouped.archive`
   * is intentionally empty (the cache-backed board scan excludes the archive
   * partition), so the Archive view reads here instead. Returns a slim,
   * newest-first slice plus the full unpaged `total` so the caller can drive
   * "load more" and an accurate empty state. No full disk walk per call —
   * the backend serves this from the same cached scan that feeds the board.
   */
  getArchivedTasks(opts: { project?: string; watchPath?: string; offset?: number; limit?: number; search?: string } = {}) {
    let params = this.withWatchPath(opts.watchPath).params ?? new HttpParams();
    if (opts.project?.trim()) params = params.set('project', opts.project.trim());
    if (typeof opts.offset === 'number') params = params.set('offset', String(opts.offset));
    if (typeof opts.limit === 'number') params = params.set('limit', String(opts.limit));
    const term = opts.search?.trim();
    if (term) params = params.set('search', term);
    return this.http.get<ArchivedTasksResponse>(`${this.baseUrl}/tasks/archive`, { params });
  }

  getWatchPaths() {
    return this.http.get<WatchPathEntry[]>(`${this.baseUrl}/watch-paths`);
  }

  /** Reconcile registry membership before resolving routes or cleaning project tabs. */
  getProjectPaths(): Observable<WatchPathEntry[]> {
    return forkJoin({ paths: this.getWatchPaths(), projects: this.getRegistryProjects() }).pipe(
      map(({ paths, projects }) => {
        const knownNames = new Set(paths.map(path => path.name));
        // A standalone Task Server registration has no local watch path.
        return [...paths, ...projects.filter(project => project.storageLocation && project.displayName
          && !project.archived && !knownNames.has(project.displayName))
          .map(project => ({ name: project.displayName, path: project.storageLocation,
            rootPath: project.rootPath ?? project.repositoryPath ?? '' }))];
      }),
    );
  }


  /**
   * F45a / ADR-0042 — list workspaces with their embedded projects.
   * Pass `includeArchived: true` to surface archived projects too
   * (default omits them).
   */
  getRegistryWorkspaces(opts?: { includeArchived?: boolean }) {
    const params = opts?.includeArchived
      ? new HttpParams().set('includeArchived', 'true')
      : undefined;
    if (this.standaloneRegistry() && !this.shellAccess.limited()) {
      return forkJoin({
        workspaces: this.http.get<{ workspaceId: string; name: string; createdAt: string }[]>('/api/v1/workspaces'),
        projects: this.getRegistryProjects(),
      }).pipe(map(({ workspaces, projects }) => workspaces.map((workspace, sortOrder) => ({
        id: workspace.workspaceId, displayName: workspace.name, sortOrder, createdAt: workspace.createdAt,
        color: null, isDefault: false, projects: projects.filter(project => project.workspaceId === workspace.workspaceId),
      }))));
    }
    // Product sessions read the legacy listing, filtered by their project bindings.
    return this.http.get<RegistryWorkspaceListItem[]>(
      this.shellAccess.limited() ? '/api/workspaces' : '/api/v1/workspaces', { params });
  }

  /**
   * Flat registry projection. Unlike GET /workspaces, this also includes
   * projects whose workspaceId is empty or no longer resolves to a real
   * workspace, so the UI can offer a recovery move for them.
   */
  getRegistryProjects(opts?: { includeArchived?: boolean }) {
    const params = opts?.includeArchived
      ? new HttpParams().set('includeArchived', 'true')
      : undefined;
    if (this.standaloneRegistry() && !this.shellAccess.limited()) {
      return this.http.get<(TaskServerProjectRegistryEntry & { createdAt: string })[]>('/api/v1/projects', { params })
        .pipe(map(rows => rows.map((row, sortOrder): RegistryProjectSummary => ({
          ...projectRegistryIdentity(row), createdAt: row.createdAt, sortOrder, color: null, sourceType: 'local-folder',
          storageLocation: '', repositoryPath: null, repositoryUrl: null, rootPath: null, urls: [],
          cliDefault: null, modelDefault: null,
        }))));
    }
    return this.http.get<RegistryProjectSummary[]>(
      this.shellAccess.limited() ? '/api/projects' : '/api/v1/projects', { params });
  }

  /** F45b — create a workspace. Returns the new record. */
  createRegistryWorkspace(displayName: string, color?: string | null) {
    if (this.standaloneRegistry()) {
      return this.http.post<{ workspaceId: string; name: string }>('/api/v1/workspaces', { name: displayName })
        .pipe(map(row => ({ id: row.workspaceId, displayName: row.name })));
    }
    return this.http.post<{ id: string; displayName: string }>(
      '/api/v1/workspaces', { displayName, color: color ?? null });
  }

  /** F45b — patch a workspace (rename / color edit). */
  updateRegistryWorkspace(id: string, patch: { displayName?: string; color?: string | null; clearColor?: boolean }) {
    return this.http.put(`${this.baseUrl}/workspaces/${encodeURIComponent(id)}`, patch);
  }

  /** F45b — reorder a workspace one slot up or down. */
  reorderRegistryWorkspace(id: string, direction: -1 | 1) {
    return this.http.post(`${this.baseUrl}/workspaces/${encodeURIComponent(id)}/reorder`, { direction });
  }

  /**
   * F66 — delete a workspace. The backend refuses the default workspace (409)
   * and also refuses (409) any non-default workspace that still has projects
   * assigned, with a "move all N projects out first" message in the error
   * body. Projects are never auto-moved; the operator empties the workspace,
   * then it is deletable.
   */
  deleteRegistryWorkspace(id: string) {
    return this.http.delete<{ deletedId: string }>(
      `${this.baseUrl}/workspaces/${encodeURIComponent(id)}`);
  }

  /** F45b — patch a project record (rename / short-code / color / workspace / archived / paths). */
  updateRegistryProject(projId: string, patch: {
    displayName?: string;
    shortCode?: string;
    color?: string | null;
    clearColor?: boolean;
    workspaceId?: string;
    archived?: boolean;
    repositoryPath?: string;
    clearRepositoryPath?: boolean;
    rootPath?: string;
    clearRootPath?: boolean;
    repositorySubfolder?: string;
    clearRepositorySubfolder?: boolean;
    repositoryUrl?: string;
    clearRepositoryUrl?: boolean;
    cliDefault?: CliType;
    clearCliDefault?: boolean;
    modelDefault?: string;
    clearModelDefault?: boolean;
    executionRunner?: string;
    clearExecutionRunner?: boolean;
  }) {
    return this.http.put<RegistryProjectSummary>(`${this.baseUrl}/projects/${encodeURIComponent(projId)}`, patch);
  }

  /** Create a registry project. Backend chooses projects/PROJ-NNN/tasks; no storage path is accepted from the UI. */
  createRegistryProject(body: CreateRegistryProjectRequest, registration?: { projectId: string; integrationRef: string }):
    Observable<Pick<RegistryProjectSummary, 'id' | 'displayName' | 'repositoryPath'>> {
    if (registration) {
      return this.http.post<{ projectId: string }>('/api/v1/projects/registrations', {
        ...registration, workspaceId: body.workspaceId, name: body.displayName, taskKeyPrefix: body.shortCode,
        repositoryUrl: body.repositoryUrl, pinnedRunnerId: body.executionRunner,
      }).pipe(map(row => ({ id: row.projectId, displayName: body.displayName, repositoryPath: null })));
    }
    return this.http.post<RegistryProjectSummary>('/api/v1/projects', body);
  }

  // ----- Project URLs (per-project watchable dev-server / preview URLs) -----

  /** Detected URL suggestions from the project's repo (package.json / angular.json / README). */
  getProjectUrlSuggestions(projId: string) {
    return this.http.get<ProjectUrlSuggestion[]>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/url-suggestions`);
  }

  /** Add a URL to the project. Returns the updated project record. */
  addProjectUrl(projId: string, body: { label: string; url: string; startRule?: ProjectUrlStartRule | null }) {
    return this.http.post<RegistryProjectSummary>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls`, body);
  }

  /** Update an existing URL (label / url / start rule). */
  updateProjectUrl(projId: string, urlId: string, body: { label: string; url: string; startRule?: ProjectUrlStartRule | null }) {
    return this.http.put<RegistryProjectSummary>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls/${encodeURIComponent(urlId)}`, body);
  }

  /** Remove a URL by id. Returns the updated project record. */
  removeProjectUrl(projId: string, urlId: string) {
    return this.http.delete<RegistryProjectSummary>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls/${encodeURIComponent(urlId)}`);
  }

  /** Start/restart the owned dev server and return its observable session. */
  startProjectUrl(projId: string, urlId: string) {
    return this.http.post<ProjectUrlProcessSnapshot>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls/${encodeURIComponent(urlId)}/start`, {});
  }

  /** Current owned process, or null (HTTP 204) when Studio did not start one. */
  getProjectUrlProcess(projId: string, urlId: string) {
    return this.http.get<ProjectUrlProcessSnapshot | null>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls/${encodeURIComponent(urlId)}/process`);
  }

  /** Explicitly stop the process tree owned for this URL. */
  stopProjectUrlProcess(projId: string, urlId: string) {
    return this.http.delete<ProjectUrlProcessSnapshot>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls/${encodeURIComponent(urlId)}/process`);
  }

  /** AGT-2180 — full actionable diagnosis (process, TCP, HTTP, content). */
  diagnoseProjectUrl(projId: string, urlId: string) {
    return this.http.get<ProjectUrlDiagnostic>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls/${encodeURIComponent(urlId)}/diagnostic`);
  }

  /** AGT-2180 — bounded quick-setup validation; never persists the candidate. */
  testProjectUrlSetup(projId: string, body: { label?: string; url: string; startRule: ProjectUrlStartRule | null }) {
    return this.http.post<ProjectUrlDiagnostic>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}/urls/test`, body);
  }


  /**
   * F46 — destructive project delete. The backend removes the on-disk
   * project storage (every lane + task), drops the matching WatchPaths
   * entry, then removes the registry record — deterministically and
   * without leaving an orphan folder behind. Returns the deleted record's
   * id / displayName / storageLocation so the UI can surface a toast and
   * purge any stale tabs keyed by the old project name.
   */
  deleteRegistryProject(projId: string) {
    return this.http.delete<{ deletedId: string; displayName: string; storageLocation: string }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projId)}`);
  }

  /**
   * Create a new (empty) workspace. The backend slugs the name into a
   * folder under `{TaskRepository}/projects/{slug}`, materialises the
   * directory, and appends a `WatchPathEntry` to `appsettings.Local.json`.
   * Returns the resolved entry; throws via HttpClient on validation
   * (400) or name collision (409).
   */
  createWorkspace(name: string) {
    return this.http.post<WatchPathEntry>(`${this.baseUrl}/watch-paths`, { name });
  }

  /**
   * Remove a workspace by name. The backend refuses (HTTP 409) when the
   * workspace still contains job folders, returning the live `jobCount`
   * in the error body so the UI can render a clear "still has N jobs"
   * message. The on-disk folder is left in place so a re-create with
   * the same name is reversible.
   */
  deleteWorkspace(name: string) {
    return this.http.delete<{ name: string }>(
      `${this.baseUrl}/watch-paths/${encodeURIComponent(name)}`,
    );
  }

  createJob(req: CreateTaskRequest) {
    return this.http.post<{ id: string; taskKey?: string | null; routing?: import('../models/task.model').ComponentRoutingResolution | null }>(`${this.baseUrl}/tasks`, req);
  }

  resolveComponentRouting(body: import('../models/task.model').ComponentRoutingRequest) {
    return this.http.post<import('../models/task.model').ComponentRoutingResolution>(
      `${this.baseUrl}/component-routing/resolve`, body);
  }

  updateOwnershipMapping(
    projectId: string,
    mappingId: string,
    body: import('../models/task.model').ComponentOwnershipMapping,
  ) {
    return this.http.put<import('../models/task.model').ComponentOwnershipMapping>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectId)}/ownership-mappings/${encodeURIComponent(mappingId)}`,
      body,
    );
  }

  /**
   * Pre-filled coding-task draft derived from a finished planning task. The
   * detail view feeds this into the create-task modal (see
   * CreateTaskFormService.openPromotePlanning). 400 when the source is not a
   * planning task.
   */
  getPromoteToCoding(jobId: string, watchPath?: string) {
    return this.http.get<PromoteToCodingResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/promote-to-coding`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Implementation slices a published concept Dossier proposes, plus the
   * slices that already have a card. `jobId` may be the card key; `project`
   * scopes a key lookup when no watch path is known (the Dossier view).
   */
  getPromoteConcept(jobId: string, watchPath?: string, project?: string) {
    return this.http.get<import('../models/task.model').PromoteConceptResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/promote-concept`,
      this.withProjectOrWatchPath(watchPath, project),
    );
  }

  /** Creates one card per selected slice. It never moves the concept card. */
  promoteConcept(jobId: string, itemIndexes: number[], watchPath?: string, project?: string) {
    return this.http.post<import('../models/task.model').PromoteConceptTasksResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/promote-concept`,
      { itemIndexes },
      this.withProjectOrWatchPath(watchPath, project),
    );
  }

  private withProjectOrWatchPath(watchPath?: string, project?: string): { params?: HttpParams } {
    if (watchPath || !project) return this.withWatchPath(watchPath);
    return { params: new HttpParams().set('project', project) };
  }

  /**
   * AGT-2069 — declare (or clear) "no follow-up intended" on a planning task.
   * This satisfies the spawn-contract completion gate without producing
   * follow-up cards, by an explicit operator call. Returns the recomputed
   * spawn summary so the detail can update without a re-fetch. 400 when the
   * task is not a planning task.
   */
  setPlanningClosure(jobId: string, declared: boolean, reason: string | null, watchPath?: string) {
    return this.http.post<import('../models/task.model').PlanningSpawnSummary>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/planning-closure`,
      { declared, reason },
      this.withWatchPath(watchPath),
    );
  }

  setConceptDossier(
    jobId: string,
    body: { path?: string | null; noDossierNeeded: boolean; reason?: string | null },
    watchPath?: string,
  ) {
    return this.http.post<import('../models/task.model').ConceptDossierSummary>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/concept-dossier`,
      body,
      this.withWatchPath(watchPath),
    );
  }

  // Tag registry + per-job tag mutation. Backlog-lane spec.
  listTags() {
    return this.http.get<import('../models/task.model').TagRegistryEntry[]>(`${this.baseUrl}/tags`);
  }

  createTag(req: { id?: string; label: string; color?: string; description?: string }) {
    return this.http.post<import('../models/task.model').TagRegistryEntry>(
      `${this.baseUrl}/tags`,
      req,
    );
  }

  deleteTag(id: string) {
    return this.http.delete(`${this.baseUrl}/tags/${encodeURIComponent(id)}`);
  }

  setJobTags(jobId: string, tags: string[], watchPath?: string) {
    return this.http.put(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/tags`,
      { tags },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  /**
   * F34 / AGT-2029: replace-all write of a task's cross-references. Each list
   * becomes the full set for its relation kind. Hard errors (self-reference,
   * dependsOn cycle) return 400 with a per-edge `errors[]` body. An unknown key
   * is NOT a hard failure - the waits-on target may be created later - so the
   * write persists and the unknown edges come back as `warnings[]`. Returns the
   * `{ references, warnings }` envelope on success.
   */
  setTaskReferences(
    jobId: string,
    references: import('../models/task.model').TaskReferences,
    watchPath?: string,
  ) {
    return this.http.put<import('../models/task.model').SetTaskReferencesResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/references`,
      references,
      this.withWatchPath(watchPath),
    );
  }

  /** Audited incremental dependency edit; add + remove atomically re-points an edge. */
  editTaskWaitsOn(
    jobId: string,
    edit: {
      add?: (string | { key: string; releaseGate?: boolean; requiresCompletion?: boolean })[];
      remove?: string[];
      reason: string;
      requireCycleEdge?: boolean;
    },
    watchPath?: string,
  ) {
    return this.http.put<{
      waitsOn: (string | { key: string; releaseGate?: boolean; requiresCompletion?: boolean })[];
      changed: boolean;
      cycleResolved: boolean;
      message: string;
    }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/waits-on`,
      {
        add: edit.add ?? [],
        remove: edit.remove ?? [],
        reason: edit.reason,
        requireCycleEdge: edit.requireCycleEdge ?? false,
      },
      this.withWatchPath(watchPath),
    );
  }

  /**
   * AGT-2795: record the decider's choice on a decision card. The backend
   * checks the named decider, writes the wiki record, and moves the card to
   * the completed lane, which unblocks its dependants. Rationale is optional.
   * AGT-5592: without an option the rationale is the answer in the decider's own words.
   */
  decideCard(jobId: string, optionId: string | null, rationale: string, watchPath?: string,
    fence?: { project: string; revision: string },
  ) {
    return this.http.post<DecisionActionResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/decision`,
      optionId === null ? { ownAnswer: true, rationale } : { optionId, rationale },
      fence ? { params: { project: fence.project }, headers: { 'If-Match': fence.revision } }
        : this.withWatchPath(watchPath),
    );
  }

  /** AGT-2795: reopen a decided card with a required note; re-blocks its dependants. */
  reopenDecision(jobId: string, note: string, watchPath?: string, project?: string) {
    return this.http.post<DecisionActionResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/decision/reopen`,
      { note },
      project ? { params: { project } } : this.withWatchPath(watchPath),
    );
  }

  /** Explicit content approval for release-gated dependents; never inferred from lane state. */
  setTaskReleased(jobId: string, released: boolean, watchPath?: string) {
    return this.http.put<{ released: boolean }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/release`,
      { released },
      this.withWatchPath(watchPath),
    );
  }

  /**
   * AGT-5029: mark the card to run alone in its project with a reason, or
   * clear the mark. The answer carries the stored mark (null once cleared).
   */
  setExclusive(jobId: string, exclusive: boolean, reason: string | null, watchPath?: string) {
    return this.http.put<{ key: string; state: string; exclusive: ExclusiveMark | null; changed: boolean }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/exclusive`,
      exclusive ? { exclusive, reason } : { exclusive },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  /** AGT-3580: clear a recorded runner refusal so the next dispatch tick offers the card again. */
  clearDispatchRejection(jobId: string, watchPath?: string) {
    return this.http.delete<{ message: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/dispatch-rejection`,
      this.withWatchPath(watchPath),
    );
  }

  /** AGT-3580: run project intake on one Ready card now instead of waiting for the next tick. */
  runTaskIntake(jobId: string, watchPath?: string) {
    return this.http.post<{ outcome: string; reason: string; details: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/intake`,
      { watchPath: watchPath ?? '' },
    );
  }

  /** AGT-3580: place a project at a runner through the existing execution-runner route. */
  setProjectExecutionLocation(projectName: string, executionLocation: string) {
    return this.http.put<{ executionLocation?: string }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/execution-runner`,
      { executionLocation },
    );
  }

  /**
   * F34 reverse-index: tasks that reference this one. Optional `kind` narrows
   * to a single relation (e.g. `dependsOn` for the "who depends on X" filter).
   * Empty array when nothing points at the task (or it has no stable key).
   */
  getTaskDependents(
    jobId: string,
    kind?: import('../models/task.model').TaskReferenceKind,
    watchPath?: string,
  ) {
    const base = this.withWatchPath(watchPath);
    const params = kind ? (base.params ?? new HttpParams()).set('kind', kind) : base.params;
    return this.http.get<import('../models/task.model').TaskReferenceLink[]>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/dependents`,
      params ? { params } : {},
    );
  }

  /**
   * AGT-2050 batch projection (the same one the inline microcard hydrator uses):
   * resolve a set of task keys to their compact live-or-ghost reference status.
   * Keys whose project short-code is unknown are dropped by the backend, so the
   * result may be shorter than the input; a known key with no live task comes
   * back as a ghost (`exists === false`). Reused by the wiki cross-reference
   * panel so a wiki page renders its related tasks with the very same microcard.
   */
  getReferenceStatuses(keys: string[]) {
    return this.http
      .post<{ items: import('../components/task-reference-microcard/task-reference-microcard').TaskReferenceStatus[] }>(
        `${this.baseUrl}/tasks/reference-status`,
        { keys },
      )
      .pipe(map((r) => r.items ?? []));
  }

  /**
   * The deployment-configured default CLI + model for the code-review step.
   * The panel seeds its picker from this when the operator has no remembered
   * last-used pair, so a `CodeReviewStep:DefaultModel` set in appsettings
   * actually surfaces in the UI instead of a hard-coded guess.
   */
  codeReviewDefaults() {
    return this.http.get<CodeReviewDefaults>(`${this.baseUrl}/tasks/code-review/defaults`);
  }

  /**
   * List the code-review-step artifacts for one job. Each entry carries the
   * frontmatter fields (verdict, summary, model, runAt) so the panel can
   * render rows without fetching every MD body.
   */
  listCodeReviews(jobId: string, watchPath?: string) {
    return this.http.get<{ entries: CodeReviewListEntry[] }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/code-review/list`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * AGT-2717: the canonical merge of every review attempt across both planes.
   * Task detail already carries the same object as `info.reviewProjection`;
   * use this when a caller only needs the review head without the full
   * task-detail payload.
   */
  getReviewProjection(jobId: string, watchPath?: string) {
    return this.http.get<ReviewProjectionView>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/review-projection`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Run one user-triggered code-review step against the job's most recent
   * commit. Synchronous: the response arrives once the underlying CLI call
   * has finished, so the UI can keep a spinner up for the duration.
   */
  runCodeReview(
    jobId: string,
    body: { model?: string; cliType?: string; thinkingLevel?: string | null; commit?: string; mode?: 'verdict' | 'grade' },
    watchPath?: string,
  ) {
    return this.http.post<CodeReviewRunResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/code-review`,
      body,
      this.withWatchPath(watchPath),
    );
  }

  /** Add an implemented post-step to an existing card and run only that step. */
  runTaskPostStep(jobId: string, stepId: string, watchPath?: string) {
    return this.http.post<{
      stepId: string;
      attempt: number;
      status: string;
      summary: string;
      artifactRef?: string | null;
    }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/pipeline/steps/${encodeURIComponent(stepId)}/run`,
      { watchPath, addToCard: true },
    );
  }

  /** Run only the missing requirement-fit review of a report card's delivered results. */
  reviewTaskResults(jobId: string, watchPath?: string) {
    return this.http.post<{
      stepId: string;
      ran: boolean;
      status: string | null;
      summary: string;
    }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/review-results`,
      { watchPath },
    );
  }

  /**
   * Read one code-review MD body. Used by the panel to expand a row inline.
   */
  readCodeReview(jobId: string, fileName: string, watchPath?: string) {
    return this.http.get<{ fileName: string; content: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/code-review/${encodeURIComponent(fileName)}`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Acknowledge or un-acknowledge a review-evidence finding. Append-only:
   * the backend writes a new line into `results/review-evidence.jsonl`
   * with the same `id` and the updated `acknowledged` flag.
   */
  acknowledgeReviewEvidence(
    jobId: string,
    evidenceId: string,
    acknowledged: boolean,
    watchPath?: string,
  ) {
    return this.http.post(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/review-evidence/${encodeURIComponent(evidenceId)}/acknowledge`,
      { acknowledged },
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Create a queued follow-up task in the same project, prefilled with the
   * finding's title + body + linked artifacts/file refs. Returns the new
   * job's id plus its stable key so the UI can route without exposing the
   * project's filesystem location.
   */
  createReviewEvidenceFollowup(
    jobId: string,
    evidenceId: string,
    body: { title?: string; targetState?: string },
    watchPath?: string,
  ) {
    return this.http.post<{ jobId: string; taskKey?: string; targetState: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/review-evidence/${encodeURIComponent(evidenceId)}/follow-up`,
      body,
      this.withWatchPath(watchPath),
    );
  }

  setJobTaskType(jobId: string, taskType: string, watchPath?: string) {
    return this.http.put(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/task-type`,
      { taskType },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  updateJobFile(jobId: string, fileName: string, content: string, watchPath?: string) {
    return this.http.put(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/files/${encodeURIComponent(fileName)}`,
      { content },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  /**
   * Lists supported Markdown, HTML, and aspect JSON documents in the job root
   * (status.md excluded). Drives the Files tab in the detail view; cheap
   * manifest call so the tab can fetch individual contents lazily through
   * {@link readJobFile}.
   */
  listJobArtifacts(jobId: string, watchPath?: string) {
    return this.http.get<TaskArtifactsResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/artifacts`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Reads one file from the job root. Used by the Files tab to lazily
   * fetch the content of an aspect, note, HTML, or other document card when
   * the user expands it. Returns the body as plain text.
   */
  readJobFile(jobId: string, fileName: string, watchPath?: string) {
    const opts = this.withWatchPath(watchPath);
    return this.getUtf8Text(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/files/${encodeURIComponent(fileName)}`,
      opts,
    );
  }

  /** Read a task-owned result artifact through the guarded results endpoint. */
  readTaskResult(jobId: string, fileName: string, watchPath?: string) {
    return this.getUtf8Text(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/results/${encodeURIComponent(fileName)}`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Git-backed history for one task file, served by the Slice 2 file-source
   * API. `scope: 'code'` reads the dev-seat repository checkout, so it is
   * routed to the separately named local `/checkout/{path}/history` route
   * instead of the Task Server-backed default (see `readTaskFile`).
   */
  getTaskFileHistory(
    jobId: string,
    path: string,
    watchPath?: string,
    scope: TaskFileSourceScope = 'auto',
  ) {
    const base =
      scope === 'code'
        ? `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/checkout/${this.encodeTaskFilePath(path)}/history`
        : `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/files/${this.encodeTaskFilePath(path)}/history`;
    return this.http.get<TaskFileHistoryEntry[]>(
      base,
      this.withFileSourceParams(watchPath, scope === 'code' ? undefined : scope),
    );
  }

  /**
   * Previous generated Results. Older cards gain their pre-snapshot Results
   * from a background workspace-git backfill; the `X-Result-History-Legacy`
   * header says whether that backfill is still pending, complete, or failed.
   * A response without the header is treated as complete.
   */
  getResultHistory(jobId: string, watchPath?: string): Observable<ResultHistoryList> {
    return this.http.get<ResultHistoryEntry[]>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/result-history`,
      { ...this.withWatchPath(watchPath), observe: 'response' },
    ).pipe(
      map(response => ({
        entries: response.body ?? [],
        legacy: parseResultHistoryLegacyState(response.headers.get('X-Result-History-Legacy')),
      })),
    );
  }

  /** Read one immutable previous Result selected from the Result tab. */
  readResultHistory(jobId: string, versionId: string, watchPath?: string) {
    return this.http.get<ResultHistoryDocument>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/result-history/${encodeURIComponent(versionId)}`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Read the current (live) content of a task file. With `scope: 'code'`
   * this reads an arbitrary source file relative to the repo root (the
   * backend resolves + guards it with `IsWithin`), which is what the
   * clickable protocol source references use to open a file in the
   * source viewer. Returns the body as plain UTF-8 text.
   *
   * Task-owned file reads (the default `auto`/`workspace` scope) are Task
   * Server authority and stay on `/files/{path}`. A repository-checkout read
   * (`scope: 'code'`) crosses into the dev seat, so it is routed to the
   * separately named local `/checkout/{path}` route instead - the Task
   * Server never resolves or serves live repository content.
   */
  readTaskFile(
    jobId: string,
    path: string,
    watchPath?: string,
    scope: TaskFileSourceScope = 'auto',
  ) {
    const base =
      scope === 'code'
        ? `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/checkout/${this.encodeTaskFilePath(path)}`
        : `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/files/${this.encodeTaskFilePath(path)}`;
    return this.getUtf8Text(
      base,
      this.withFileSourceParams(watchPath, scope === 'code' ? undefined : scope),
    );
  }

  /** Read one file version at a specific commit SHA. See {@link readTaskFile} for the scope=code routing split. */
  readTaskFileAt(
    jobId: string,
    path: string,
    sha: string,
    watchPath?: string,
    scope: TaskFileSourceScope = 'auto',
  ) {
    const base =
      scope === 'code'
        ? `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/checkout/${this.encodeTaskFilePath(path)}`
        : `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/files/${this.encodeTaskFilePath(path)}`;
    return this.getUtf8Text(
      base,
      this.withFileSourceParams(watchPath, scope === 'code' ? undefined : scope, { at: sha }),
    );
  }

  reorderJobs(jobs: TaskOrderItem[]) {
    return this.http.post(`${this.baseUrl}/tasks/reorder`, { jobs });
  }

  /**
   * "Do Next" from the detail view: ask the backend to atomically promote
   * this job to the head of its project's ready queue. Single round-trip,
   * no client-side knowledge of sibling jobs required.
   */
  moveJobToTop(jobId: string, watchPath?: string) {
    return this.http.post<{ position: number }>(
      `${this.taskV1Url(jobId)}/move-to-top`,
      null,
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  setReviewPriority(jobId: string, priority: 'urgent' | 'normal', watchPath?: string) {
    return this.http.post<{ priority: 'urgent' | 'normal'; position: number | null }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/review-priority`,
      { priority },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  changeProject(jobId: string, targetWatchPath: string, watchPath?: string) {
    return this.http.post(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/change-project`,
      { targetWatchPath },
      this.withWatchPath(watchPath),
    ).pipe(this.afterRemoval(jobId, watchPath));
  }

  /** `reason` (AGT-3624) is the written reason for deleting unintegrated work. */
  deleteJob(jobId: string, watchPath?: string, reason?: string | null) {
    const options = this.withWatchPath(watchPath);
    const params = reason ? (options.params ?? new HttpParams()).set('reason', reason) : options.params;
    return this.http.delete(
      this.taskV1Url(jobId),
      params ? { params } : {},
    ).pipe(this.afterRemoval(jobId, watchPath));
  }

  // Git
  getGitStatus(jobId: string, watchPath?: string) {
    return this.http.get<GitStatus>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/git/status`,
      this.withWatchPath(watchPath),
    );
  }

  getGitDiff(jobId: string, path: string | null, watchPath?: string) {
    // `path` scopes the diff to one file. It MUST go through HttpParams.set
    // (via withWatchPathAndPath) — assigning it as a plain property on the
    // immutable HttpParams from withWatchPath() is silently ignored by
    // HttpClient, which dropped the param whenever watchPath was present and
    // made the backend return the whole-tree diff instead of the file's.
    const opts = path ? this.withWatchPathAndPath(watchPath, path) : this.withWatchPath(watchPath);
    return this.getUtf8Text(`${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/git/diff`, opts);
  }

  commitJob(jobId: string, message: string, watchPath?: string) {
    return this.http.post<{ sha?: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/git/commit`,
      { message },
      this.withWatchPath(watchPath),
    );
  }

  generateCommitMessage(jobId: string, watchPath?: string) {
    return this.http.post<{ message: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/git/generate-message`,
      {},
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Commit-provenance & landed-state (ASS-1724). Persisted append-only facts
   * plus the live graph-derived landed-state, ladder, and per-commit membership.
   * Recomputed server-side on every call so it tracks develop/main as they move.
   */
  getTaskProvenance(jobId: string, watchPath?: string): Observable<TaskProvenanceView | null> {
    // Served from the Git fact store (AGT-3323); a warming answer retries and
    // then reads as "not loaded" rather than as an empty ladder.
    return this.http.get<TaskProvenanceView>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/provenance`,
      this.withWatchPath(watchPath),
    ).pipe(retryWhileWarming(), map((view) => (isGitFactsWarming(view) ? null : view)));
  }

  /**
   * AGT-2817 - the per-card deployment answer, decided by git containment:
   * is this delivery integrated, which merge carried it, and is it contained
   * in the released line? Used by the card surface and by the archive guard
   * when the board projection carries no verdict yet, so an absent projection
   * is resolved rather than reported as "not integrated".
   */
  getDeliveryClaim(jobId: string, watchPath?: string) {
    // Containment reads `unknown` until the card's Git facts are published
    // (factsState warming or stale); re-ask a few times before settling.
    return this.http.get<TaskDeliveryClaimAnswer>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/delivery-claim`,
      this.withWatchPath(watchPath),
    ).pipe(retryWhileWarming());
  }

  // Per-task commit snapshot — what the auto-commit recorded on the
  // progress→review transition, plus a live re-derivation of the file list.
  getJobCommit(jobId: string, watchPath?: string) {
    return this.http.get<TaskCommitDetail>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/commit`,
      this.withWatchPath(watchPath),
    ).pipe(retryWhileWarming());
  }

  getJobCommitDiff(jobId: string, path: string | null, watchPath?: string) {
    // See getGitDiff: scope the commit diff to one path via HttpParams.set,
    // not a plain property on the immutable HttpParams (which is dropped).
    const opts = path ? this.withWatchPathAndPath(watchPath, path) : this.withWatchPath(watchPath);
    return this.getUtf8Text(`${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/commit/diff`, opts);
  }

  /**
   * Aggregated file list across every commit attributed to this task. This is
   * the default review view when a task carries a commit chain.
   */
  getJobCommitFilesAggregate(jobId: string, watchPath?: string) {
    return this.http.get<{ files: GitFileChange[] }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/commits/files`,
      this.withWatchPath(watchPath),
    ).pipe(retryWhileWarming());
  }

  /**
   * Aggregated diff across every commit attributed to this task, optionally
   * scoped to one path. The backend concatenates only the task-owned commits.
   */
  getJobCommitDiffAggregate(jobId: string, path: string | null, watchPath?: string) {
    const opts = path ? this.withWatchPathAndPath(watchPath, path) : this.withWatchPath(watchPath);
    return this.http.get<{ diff: string; state?: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/commits/diff`,
      opts,
    ).pipe(retryWhileWarming());
  }

  /**
   * File list for a specific commit in this task's commit chain. Validates
   * server-side that the SHA actually belongs to this job, so the endpoint
   * cannot be coaxed into showing arbitrary repository history.
   */
  getJobCommitFilesBySha(jobId: string, sha: string, watchPath?: string) {
    return this.http.get<{ sha: string; files: GitFileChange[] }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/commits/${encodeURIComponent(sha)}/files`,
      this.withWatchPath(watchPath),
    ).pipe(retryWhileWarming());
  }

  /**
   * Diff text for a specific commit in this task's commit chain, optionally
   * scoped to one path. Drives the multi-commit detail view when the user
   * picks any commit other than the latest.
   */
  getJobCommitDiffBySha(jobId: string, sha: string, path: string | null, watchPath?: string) {
    // See getGitDiff: scope to one path via HttpParams.set, not a plain
    // property on the immutable HttpParams (which is dropped).
    const opts = path ? this.withWatchPathAndPath(watchPath, path) : this.withWatchPath(watchPath);
    return this.http.get<{ diff: string; state?: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/commits/${encodeURIComponent(sha)}/diff`,
      opts,
    ).pipe(retryWhileWarming());
  }

  /**
   * Full working-tree text of one file, for the git-pane's rendered md/html
   * preview (AGT-2008). Returns `{ content, isBinary }`; a binary blob comes
   * back with empty content + `isBinary: true` so the pane shows a
   * "not previewable" note instead of raw bytes.
   */
  getGitFileContent(jobId: string, path: string, watchPath?: string) {
    return this.http.get<GitFileContentResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/git/file`,
      this.withWatchPathAndPath(watchPath, path),
    );
  }

  /**
   * File text at a specific commit in this task's chain, for the commit-mode
   * md/html preview. Mirrors {@link getGitFileContent}; the SHA is validated
   * server-side as a known job commit.
   */
  getJobCommitFileBySha(jobId: string, sha: string, path: string, watchPath?: string) {
    return this.http.get<GitFileContentResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/commits/${encodeURIComponent(sha)}/file`,
      this.withWatchPathAndPath(watchPath, path),
    ).pipe(retryWhileWarming());
  }

  openInVsCode(jobId: string, watchPath?: string) {
    return this.http.post(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/open-in-vscode`,
      {},
      this.withWatchPath(watchPath),
    );
  }

  getClaudeSessionInfo(jobId: string, watchPath?: string) {
    return this.http.get<ClaudeSessionResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/claude/session-info`,
      this.withWatchPath(watchPath),
    );
  }

  /** Per-job session-event log: start/continue/recovery rows + sessionChain. */
  getSessionEvents(jobId: string, watchPath?: string) {
    return this.http.get<SessionEventsResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/session-events`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Per-job derived view of "what the agent actually did" - folded from
   * session-events.jsonl + tool-calls.jsonl. Drives the Overview tab's
   * Agent Work block.
   */
  getAgentWorkSummary(jobId: string, watchPath?: string) {
    return this.http.get<AgentWorkSummary>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/agent-work-summary`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Drill-down companion to {@link getAgentWorkSummary}: the same
   * tool-calls.jsonl rows folded into per-tool groups, each carrying the
   * individual calls (command / file / pattern + outcome) so the Overview
   * tab can show *what* the agent did, not just a count. Fetched lazily on
   * first expand.
   */
  getAgentWorkDetail(jobId: string, watchPath?: string) {
    return this.http.get<AgentWorkDetail>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/agent-work-detail`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Per-job task plan that drives the plan strip above the activity log:
   * the agent's own TodoWrite / update_plan items with sub-actions derived
   * by replaying plan-snapshots.jsonl + tool-calls.jsonl. Read-only, no
   * model call.
   */
  getPlan(jobId: string, watchPath?: string) {
    return this.http.get<TaskPlanView>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/plan`,
      this.withWatchPath(watchPath),
    );
  }

  /** Per-job run timeline: ordered list of CLI invocations + aggregates. */
  getRunTimeline(jobId: string, watchPath?: string) {
    return this.http.get<RunTimeline>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/runs`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Per-job pipeline: the static step catalogue this job targets, the
   * recorded per-step execution, a derived per-step + task-total cost
   * breakdown, and the per-project step config. Drives the Overview
   * pipeline block (pre/post steps, status, per-step tokens/cost, total).
   */
  getJobPipeline(jobId: string, watchPath?: string) {
    return this.http.get<TaskPipelineResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/pipeline`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Raw step-call prompts captured at central dispatch into
   * `.metadata/prompts.jsonl` (aspects, code-review-grade, ...). The Overview
   * "Prompt" affordance on a pipeline step reads this to show the exact prompt
   * that step sent to the CLI. Main-run prompts / follow-ups are deliberately
   * absent here — they already live in `prompt.md` / chat.
   */
  getStepPrompts(jobId: string, watchPath?: string) {
    return this.http.get<StepPromptsResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/step-prompts`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Per-task event ledger (`logs/timeline.jsonl`, ADR-0049 / ASS-566):
   * the unified chronological list of lifecycle events including the
   * orchestrator's completion-loop verdicts (accept / reopen / escalate).
   * Drives the Overview attempt-cycle indicator + the Timeline tab.
   */
  getTaskTimeline(jobId: string, watchPath?: string) {
    return this.http.get<TaskTimelineEvent[]>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/timeline`,
      this.withWatchPath(watchPath),
    );
  }

  /** Commits whose author date falls inside the given run's wall-clock window. */
  getRunCommits(jobId: string, runIndex: number, watchPath?: string) {
    return this.http.get<RunCommitsResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/runs/${runIndex}/commits`,
      this.withWatchPath(watchPath),
    ).pipe(retryWhileWarming());
  }

  /** Aggregated file list for one run's SHA range - drives the run git viewer's file tree. */
  getRunFiles(jobId: string, runIndex: number, watchPath?: string) {
    return this.http.get<RunFilesResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/runs/${runIndex}/files`,
      this.withWatchPath(watchPath),
    ).pipe(retryWhileWarming());
  }

  /** Unified diff for one path inside a run's SHA range. */
  getRunDiff(jobId: string, runIndex: number, path: string, watchPath?: string) {
    return this.http.get<RunDiffResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/runs/${runIndex}/diff`,
      this.withWatchPathAndPath(watchPath, path),
    ).pipe(retryWhileWarming());
  }

  /** The exact context (rendered prompt) handed to the agent for one run. Fetched on demand from the run card. */
  getRunContext(jobId: string, runIndex: number, watchPath?: string) {
    return this.http.get<RunContextResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/runs/${runIndex}/context`,
      this.withWatchPath(watchPath),
    );
  }

  getRegressionRadar(jobId: string, watchPath?: string) {
    return this.http.get<RegressionRadarResult>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/regression-radar`,
      this.withWatchPath(watchPath),
    );
  }

  getProjectRegressionRadar(projectName: string) {
    return this.http.get<RegressionRadarResult>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/regression-radar`,
    );
  }

  // CLI execution
  startJob(jobId: string, watchPath?: string, model?: string, cliType?: CliType, thinkingLevel?: string) {
    const body: { model?: string; cliType?: CliType; thinkingLevel?: string } = {};
    if (model) body.model = model;
    if (cliType) body.cliType = cliType;
    if (thinkingLevel) body.thinkingLevel = thinkingLevel;
    return this.http.post<ContinueTaskResponse>(
      `${this.taskV1Url(jobId)}/start`,
      body,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Pause the running CLI for this job. The optional `reason` flows into
   * the backend's RunStatusClassifier:
   *   - 'user'     (default) - explicit Pause button. Resulting status is
   *                  'stopped'; the UI may show a small toast.
   *   - 'followup' - Pause-and-Send: the UI will immediately call
   *                  continueJob afterwards, so applyExecutionState should
   *                  not pop a modal for the in-flight 'stopped' frame.
   * The string is forwarded as ?reason=...; the backend coerces unknown
   * values to 'user'.
   */
  stopJob(jobId: string, watchPath?: string, reason: 'user' | 'followup' = 'user') {
    const base = this.withWatchPath(watchPath);
    const params = (base.params ?? new HttpParams()).set('reason', reason);
    return this.http.post(
      `${this.taskV1Url(jobId)}/stop`,
      {},
      { ...base, params },
    );
  }

  continueJob(
    jobId: string,
    prompt: string,
    watchPath?: string,
    model?: string,
    cliType?: CliType,
    thinkingLevel?: string,
    mode?: ContinueMode,
    modeOverride?: string,
    reason?: string,
    baseRef?: string,
    /** Names the card's project for a caller without its watch path. */
    projectId?: string,
  ) {
    const body: {
      prompt: string;
      model?: string;
      cliType?: CliType;
      thinkingLevel?: string;
      mode?: ContinueMode;
      modeOverride?: string;
      reason?: string;
      baseRef?: string;
    } = { prompt };
    if (model) body.model = model;
    if (cliType) body.cliType = cliType;
    if (thinkingLevel) body.thinkingLevel = thinkingLevel;
    if (mode) body.mode = mode;
    if (modeOverride) body.modeOverride = modeOverride;
    if (reason) body.reason = reason;
    // AGT-3483: one of the card's own result refs; the backend refuses any other.
    if (baseRef) body.baseRef = baseRef;
    return this.http.post<ContinueTaskResponse>(
      `${this.taskV1Url(jobId, projectId)}/continue`,
      body,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * AGT-3670: the Human Review decision. Accept moves the card to Accepted;
   * send back moves it to Ready and queues the note as the next run's
   * follow-up. Both routes need `project.cards.review`, which the Reviewer
   * role holds without any card write or run control.
   */
  acceptHumanReview(jobId: string, watchPath?: string, note?: string) {
    return this.http.post<HumanReviewDecisionResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/human-review/accept`,
      note ? { note } : {},
      this.withWatchPath(watchPath),
    );
  }

  sendBackHumanReview(jobId: string, note: string, watchPath?: string) {
    return this.http.post<HumanReviewDecisionResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/human-review/send-back`,
      { note },
      this.withWatchPath(watchPath),
    );
  }

  sendPreviewFeedback(jobId: string, watchPath: string, data: FormData) {
    return this.http.post<ContinueTaskResponse>(
      `${this.taskV1Url(jobId)}/preview-feedback`,
      data,
      this.withWatchPath(watchPath),
    );
  }

  setJobModel(jobId: string, model: string | null, watchPath?: string, pinMode?: 'preference' | 'hard',
    thinkingLevel?: string) {
    return this.http.put(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/model`,
      { model, ...(pinMode ? { pinMode } : {}), ...(thinkingLevel ? { thinkingLevel } : {}) },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  /** AGT-2903: accept a catalogue migration for every eligible explicitly pinned card of a project. */
  applyProjectModelMigration(project: string, from: string) {
    return this.http.post<{ from: string; to: string; updatedTaskIds: string[]; failedTaskIds: string[] }>(
      `${this.baseUrl}/projects/${encodeURIComponent(project)}/model-migrations/apply`,
      { from },
    );
  }

  setJobThinkingLevel(jobId: string, thinkingLevel: string | null, watchPath?: string, pinMode?: 'preference' | 'hard') {
    return this.http.put(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/thinking-level`,
      { thinkingLevel, ...(pinMode ? { pinMode } : {}) },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  setJobCliType(jobId: string, cliType: CliType, watchPath?: string, useOwnSession?: boolean, pinMode?: 'preference' | 'hard') {
    const body: { cliType: CliType; useOwnSession?: boolean; pinMode?: 'preference' | 'hard' } = { cliType };
    if (pinMode) body.pinMode = pinMode;
    if (useOwnSession !== undefined) body.useOwnSession = useOwnSession;
    return this.http.put(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/cli-type`,
      body,
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  getCliModelCatalog(cliType: CliType, refresh = false) {
    const params = refresh ? new HttpParams().set('refresh', 'true') : undefined;
    return this.http.get<CliModelCatalog>(
      `${this.baseUrl}/cli/${cliType}/models`,
      params ? { params } : {},
    );
  }

  /** AGT-2716 — the model-family migration catalog (safe upgrades from a superseded model id). */
  getModelMigrationCatalog() {
    return this.http.get<ModelMigrationCatalog>(`${this.baseUrl}/cli/model-migrations`);
  }

  getCliUsageReport() {
    return this.http.get<CliUsageReport>(`${this.baseUrl}/cli/usage`);
  }

  /** Per-CLI completion contracts (how each backend signals turn completion). */
  getCliCompletionContracts() {
    return this.http.get<CliCompletionContract[]>(`${this.baseUrl}/cli/contracts`);
  }

  // Cycle 10d: quota / subscription rate-limit reporting moved to
  // QuotaApiService (`features/quota/services/`). Caller migration:
  // `inject(QuotaApiService)` instead of `inject(TaskService)` + the
  // method names stay identical.

  setJobSummary(jobId: string, summary: string | null, watchPath?: string) {
    return this.http.put<{ summary: string | null; revision: string }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/summary`,
      { summary },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  setJobTitle(jobId: string, title: string, watchPath?: string) {
    return this.http.put(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/title`,
      { title },
      this.withWatchPath(watchPath),
    ).pipe(this.afterMutation(jobId, watchPath));
  }

  getModelCatalog() {
    return this.http.get<CliModelCatalog>(`${this.baseUrl}/settings/cli/models`);
  }

  getJobOutput(jobId: string, watchPath?: string) {
    return this.http.get<CliOutputLine[]>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/output`,
      this.withWatchPath(watchPath),
    );
  }

  /**
   * Reads only the output lines after `position`; null reads the whole output
   * and its position. A server that ignores the position answers with the plain
   * list, which is the whole output.
   */
  getJobOutputAfter(jobId: string, watchPath: string | undefined, position: string | null) {
    const params = (this.withWatchPath(watchPath).params ?? new HttpParams())
      .set('position', position ?? 'start');
    return this.http.get<CliOutputDelta | CliOutputLine[]>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/output`,
      { params },
    ).pipe(map((answer): CliOutputDelta => Array.isArray(answer)
      ? { startOver: true, position: null, lines: answer }
      : answer));
  }

  refreshContextUsage(jobId: string, watchPath?: string) {
    return this.http.post<ContextUsageSnapshot>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/context-usage/refresh`,
      {},
      this.withWatchPath(watchPath),
    );
  }

  regenerateSummary(jobId: string, watchPath?: string) {
    return this.http.post(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/summary/regenerate`,
      {},
      this.withWatchPath(watchPath),
    );
  }

  /**
   * One-shot interim summary while a run is in flight. Calls Haiku
   * against the live cli-output.log and returns the markdown directly;
   * status.md on disk is left untouched so the post-run summary still
   * owns it. Used by the `Interim status` button in the protocol pane.
   */
  requestInterimSummary(jobId: string, watchPath?: string) {
    return this.http.post<{ markdown: string; durationMs: number }>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/summary/interim`,
      {},
      this.withWatchPath(watchPath),
    );
  }

  // Runner management
  getRunnerStatus() {
    return this.http.get<RunnerStatus>('/api/v1/studio/runner/status');
  }

  /**
   * Read the orchestrator's chronological feed for one project: decisions
   * made, actions taken (queued follow-ups, watchdog kills, recovery
   * fallbacks), and eventually user interventions. Backed by
   * `<watchPath>/.orchestrator/orchestrator.jsonl`.
   */
  getOrchestratorLog(projectName: string) {
    return this.http.get<OrchestratorLogResponse>(
      `${this.baseUrl}/runner/${encodeURIComponent(projectName)}/orchestrator-log`,
    );
  }

  /** Read the newest orchestrator events across every watched project. A known `etag` answers 304 when nothing changed. */
  getGlobalOrchestratorFeed(etag: string | null = null) {
    return this.http.get<import('../features/orchestrator').GlobalOrchestratorFeedResponse>(
      `${this.baseUrl}/runner/orchestrator-feed`,
      { headers: etag ? new HttpHeaders({ 'If-None-Match': etag }) : undefined, observe: 'response' },
    );
  }

  /** Read the full text of a feed entry the list marked `truncated`. */
  getOrchestratorFeedEntry(entry: import('../features/orchestrator').OrchestratorLogEntry) {
    return this.http.get<{ summary: string; reasoning: string | null }>(`${this.baseUrl}/runner/orchestrator-feed/entry`, {
      params: { project: entry.project ?? '', ts: entry.ts, topic: entry.topic, textId: entry.textId ?? '' },
    });
  }

  getOperationalStalls() {
    return this.http.get<{ count: number; cases: import('../features/orchestrator').OperationalStallCase[] }>(
      `${this.baseUrl}/watcher/stalls`,
    );
  }

  /**
   * Read the per-project list of 4-review jobs whose latest CLI output
   * carries an unresolved [[TASK_NEEDS_INPUT]] sentinel. Drives the
   * project-detail banner: when non-empty, the orchestrator owes a
   * decision (or is about to make one in the next tick).
   */
  getReviewDecisionsPending(projectName: string) {
    return this.http.get<{
      project: string;
      items: { jobId: string; title: string; reason: string | null }[];
    }>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/review-decisions-pending`);
  }

  /**
   * ADR-0027: read the *live, in-progress* decision sentinel(s) the named
   * project's running job has emitted. Distinct from
   * getReviewDecisionsPending (post-run, scoped to 4-auto-review): this
   * surface fires while the job is still in 3-progress, the moment the
   * agent prints [[TASK_NEEDS_INPUT]] / [[TASK_BLOCKED]] to stdout.
   */
  getRunnerPendingDecisions(projectName: string) {
    return this.http.get<{
      project: string;
      items: {
        jobId: string;
        title: string;
        kind: string;
        reason: string | null;
        detectedAt: string;
      }[];
    }>(`${this.baseUrl}/runner/${encodeURIComponent(projectName)}/pending-decisions`);
  }

  /**
   * Cycle 5: single-round-trip per-project snapshot. Returns settings,
   * runner status, orchestrator log tail (last 5), orchestrator session,
   * post-run pending review decisions, and live runner pending decisions
   * in one response. project-detail.refreshAll uses this to replace the
   * 6+ parallel polled GETs that pre-Cycle-5 produced ~42 requests every
   * 10 s of idle on this panel alone. Standalone endpoints stay live for
   * other consumers.
   */
  getProjectSnapshot(projectName: string) {
    return this.http.get<ProjectSnapshot>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/snapshot`,
    );
  }

  getPublishPanel(projectName: string, targetId: string) {
    return this.http.get<PublishActionPanel>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/publish/${encodeURIComponent(targetId)}/panel`,
    );
  }

  setPublishAutomation(projectName: string, targetId: string, mode: PublishAutomationMode) {
    return this.http.put<{ targetId: string; mode: PublishAutomationMode }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/publish/automation`,
      { targetId, mode },
    );
  }

  publishPackage(projectName: string, targetId: string, version: string, dryRun = false) {
    return this.http.post<PublishWorkflowRun>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/publish/package`,
      { targetId, version, dryRun },
    );
  }

  deployWebsite(projectName: string) {
    return this.http.post<PublishWorkflowRun>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/publish/website`,
      { targetId: 'website' },
    );
  }

  getPublishRun(projectName: string, targetId: string) {
    return this.http.get<PublishWorkflowRun>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/publish/${encodeURIComponent(targetId)}/run`,
    );
  }

  getPendingCrashRecoveries() {
    return this.http.get<{ pending: CrashRecoveryPending[] }>(
      `${this.baseUrl}/crash-recovery/pending`,
    );
  }

  commitCrashRecovery(id: string, confirmLarge = false) {
    return this.http.post<CrashRecoveryActionResult>(
      `${this.baseUrl}/crash-recovery/pending/${encodeURIComponent(id)}/commit${confirmLarge ? '?confirmLarge=true' : ''}`,
      {},
    );
  }

  dismissCrashRecovery(id: string) {
    return this.http.post<CrashRecoveryActionResult>(
      `${this.baseUrl}/crash-recovery/pending/${encodeURIComponent(id)}/dismiss`,
      {},
    );
  }

  repairProjectQueueHealth(projectName: string) {
    return this.http.post<{
      project: string;
      moved: unknown[];
      failed: unknown[];
      queueHealth: ProjectSnapshot['queueHealth'];
    }>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/queue-health/repair`, {});
  }

  /** All per-project settings (auto-commit, auto-push, runner mode, orchestrator model, pipeline-step overrides). */
  getAllProjectSettings() {
    return this.http.get<Record<string, ProjectSettingsEntry>>(`${this.baseUrl}/projects/settings`);
  }

  /** One project's entry of the same answer, shared by the cards of a page (AGT-5641). */
  getProjectSettings(projectName: string): Observable<ProjectSettingsEntry | undefined> {
    return this.projectSettings.read<ProjectSettingsEntry>(projectName);
  }

  /**
   * Read the resolved per-CLI permission modes for one project. `resolved`
   * has one entry per CLI (effective mode + source + spawned args, defaults
   * filled in); `overrides` holds only the CLIs the operator explicitly set;
   * `available` is the user-selectable mode id list (yolo/workspace-write/...).
   */
  getProjectCliModes(projectName: string) {
    return this.http.get<{
      resolved: Record<string, { mode: string; source: string; args: string[] }>;
      overrides: Record<string, string>;
      available: string[];
    }>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cli-modes`);
  }

  /**
   * Write one CLI's permission mode for a project. Pass an empty string to
   * clear the override (the CLI reverts to global/default = YOLO). Takes
   * effect on the next CLI spawn without a backend restart. Returns the
   * resolved mode + source + spawned args after the write.
   */
  setProjectCliMode(projectName: string, cliType: string, mode: string) {
    return this.http.put<{ cli: string; mode: string; source: string; args: string[] }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cli-mode`,
      { cliType, mode },
    );
  }

  /**
   * T1b / ASS-1742: read the resolved per-CLI context modes for one project.
   * `resolved` has one entry per CLI (effective mode + source + whether the
   * CLI can actually isolate clean state); `overrides` holds only the CLIs the
   * operator explicitly set; `available` is the user-selectable id list
   * (clean/shared).
   */
  getProjectCliContextModes(projectName: string) {
    return this.http.get<{
      resolved: Record<string, { mode: string; source: string; supported: boolean }>;
      overrides: Record<string, string>;
      available: string[];
    }>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cli-context-modes`);
  }

  /**
   * T1b / ASS-1742: write one CLI's context mode for a project. Pass an empty
   * string to clear the override (the CLI reverts to the platform default =
   * CLEAN). Takes effect on the next CLI spawn without a backend restart.
   */
  setProjectCliContextMode(projectName: string, cliType: string, mode: string) {
    return this.http.put<{ cli: string; mode: string; source: string; supported: boolean }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cli-context-mode`,
      { cliType, mode },
    );
  }

  /**
   * F35: read the resolved per-lane sort strategies for one project. The
   * `resolved` map has every lane key (defaults filled in); `overrides`
   * holds only the lanes the operator has explicitly set; `available` is
   * the user-selectable strategy id list.
   */
  getLaneSortStrategies(projectName: string) {
    return this.http.get<{
      resolved: Record<string, string>;
      overrides: Record<string, string>;
      available: string[];
    }>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/lane-sort-strategies`);
  }

  /**
   * F35: write one lane's sort strategy. Pass an empty string to clear the
   * override (the lane reverts to its built-in default). Returns the
   * resolved strategy after the write.
   */
  setLaneSortStrategy(projectName: string, lane: string, strategy: string) {
    return this.http.put<{ lane: string; strategy: string; override: string | null }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/lane-sort-strategy`,
      { lane, strategy },
    );
  }

  /**
   * Configurable pipeline-step catalogue (code-defined steps + capability
   * flags). The Settings panel renders one control row per step from this,
   * so the step list is never hardcoded on the frontend.
   */
  getPipelineCatalogue(projectName?: string | null, pipelineType?: string | null) {
    let params = new HttpParams();
    if (projectName) params = params.set('projectName', projectName);
    if (pipelineType) params = params.set('pipelineType', pipelineType);
    return this.http.get<PipelineCatalogue>(
      `${this.baseUrl}/projects/pipeline-catalogue`,
      { params },
    );
  }

  /** Visibility-only pipeline health signals; this endpoint never mutates a task. */
  getProjectPipelineHealth(projectName: string) {
    return this.http.get<PipelineHealthSnapshot>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/pipeline-health`,
    );
  }

  getGateEconomics(window: '7d' | '30d' = '7d') {
    return this.http.get<import('../features/task-pipeline/models/gate-economics.model').GateEconomicsResponse>(
      `${this.baseUrl}/gate-economics?window=${window}`);
  }

  /** AGT-3011: operator sweep health, per-card round budget and reasons. Read-only. */
  getProjectOperatorSweeps(projectName: string) {
    return this.http.get<OperatorSweepProjection>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/operator-sweeps`,
    );
  }

  /** Pause or resume one operator sweep for one project; persisted across restarts. */
  setOperatorSweepPaused(projectName: string, sweep: string, paused: boolean, reason?: string) {
    const base = `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/operator-sweeps/${encodeURIComponent(sweep)}`;
    return paused
      ? this.http.post<OperatorSweepProjection>(`${base}/pause`, { reason: reason ?? null })
      : this.http.post<OperatorSweepProjection>(`${base}/resume`, {});
  }

  probePipelineStep(projectName: string, stepId: string) {
    return this.http.post<PipelineStepProbeResult>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/pipeline-steps/${encodeURIComponent(stepId)}/probe`,
      {},
    );
  }

  /**
   * Write one per-project pipeline-step override (enabled / mode / model).
   * Omitted fields clear that facet; the backend rejects unknown step ids
   * and unsupported modes. Returns the full updated `pipelineSteps` map.
   */
  setProjectPipelineStep(
    projectName: string,
    step: {
      pipelineType?: string;
      stepId: string;
      enabled?: boolean | null;
      economyModel?: boolean | null;
      maxIterations?: number | null;
      nonBlockingReviewer?: PipelineStepSetting['nonBlockingReviewer'];
      clearNonBlockingReviewer?: boolean;
      mode?: string | null;
      cliType?: string | null;
      model?: string | null;
      thinkingLevel?: string | null;
      pinMode?: 'preference' | 'hard';
      prompt?: string | null;
      condition?: PipelineStepCondition | null;
    },
  ) {
    return this.http.put<{
      stepId: string;
      pipelineType: string;
      modelAcceptanceWarning?: string | null;
      pipelineSteps: Record<string, PipelineStepSetting>;
      pipelineStepsByType: Record<string, Record<string, PipelineStepSetting>>;
    }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/pipeline-step`,
      step,
    );
  }

  /** Persist the project-specific order for configurable pipeline steps. */
  setProjectPipelineStepOrder(projectName: string, pipelineType: string, stepIds: readonly string[]) {
    return this.http.put<{
      pipelineType: string;
      pipelineStepOrder: string[];
      pipelineStepOrderByType: Record<string, string[]>;
    }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/pipeline-step-order`,
      { pipelineType, stepIds },
    );
  }

  /** AGT-3965: Owner only; the server rebuilds queued review plans for the new tier. */
  setProjectTestingStrategy(projectName: string, strategy: TestingStrategy) {
    return this.http.put<ProjectTesting>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/testing`,
      { strategy },
    );
  }

  setProjectAutoCommit(projectName: string, enabled: boolean) {
    return this.http.put(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/auto-commit`,
      { enabled },
    );
  }

  setProjectCrashRecovery(projectName: string, enabled: boolean) {
    return this.http.put(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/crash-recovery`,
      { enabled },
    );
  }

  setProjectAutomaticFailureContinuations(projectName: string, enabled: boolean) {
    return this.http.put(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/automatic-failure-continuations`,
      { enabled },
    );
  }

  setProjectReviewRoundBudgets(projectName: string, maxDeliveredReviewRounds: number, maxAutoReissueAttempts: number) {
    return this.http.put(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/review-round-budgets`,
      { maxDeliveredReviewRounds, maxAutoReissueAttempts },
    );
  }

  /**
   * AGT-2839: project override for integration-gate review reuse. `null` clears
   * the override and falls back to the safe default (on where Remote Review
   * runs, off where it does not).
   */
  setProjectIntegrationGateReviewReuse(projectName: string, enabled: boolean | null) {
    return this.http.put<{
      integrationGateReviewReuse: boolean | null;
      integrationGateReviewReuseEffective: boolean;
    }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/integration-gate-review-reuse`,
      { enabled },
    );
  }

  setProjectReviewFollowUp(
    projectName: string,
    maxConcernRounds: number,
    scopedReviewAfterFinding: boolean,
    scopedReviewMaximumDeltaFiles: number,
  ) {
    return this.http.put(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/review-follow-up`,
      { maxConcernRounds, scopedReviewAfterFinding, scopedReviewMaximumDeltaFiles },
    );
  }

  setProjectAutoPushStrategy(
    projectName: string,
    strategy: 'never' | 'on-completed' | 'always-immediate',
  ) {
    return this.http.put(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/auto-push-strategy`,
      { strategy },
    );
  }

  setProjectOrchestratorModel(projectName: string, model: string | null) {
    return this.http.put(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/orchestrator-model`,
      { model },
    );
  }

  /** ADR-0026: read the per-project orchestrator-prep autonomy level (0..4). */
  getProjectAutonomyLevel(projectName: string) {
    return this.http.get<{ level: number }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/autonomy`,
    );
  }

  /** ADR-0026: write the per-project orchestrator-prep autonomy level. Server clamps to 0..4. */
  setProjectAutonomyLevel(projectName: string, level: number) {
    return this.http.put<{ level: number }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/autonomy`,
      { level },
    );
  }

  /**
   * Read the long-lived orchestrator session for a project. Returns
   * `{ project, session: null }` when no session has been booted yet
   * (e.g. boot is still in flight after app start, or boot failed).
   */
  getOrchestratorSession(projectName: string) {
    return this.http.get<OrchestratorSessionResponse>(
      `${this.baseUrl}/runner/${encodeURIComponent(projectName)}/orchestrator-session`,
    );
  }

  /**
   * Read the singleton global orchestrator session. The wire shape mirrors
   * the per-project endpoint (`{ project, session }`) so the UI can reuse
   * the same renderer; `project` comes back as the literal string
   * "(global)" so the user sees that this is the cross-project session.
   */
  getGlobalOrchestratorSession() {
    return this.http.get<OrchestratorSessionResponse>(
      `${this.baseUrl}/runner/global/orchestrator-session`,
    );
  }

  getOrchestratorContextSessions() {
    return this.http.get<import('../features/orchestrator').OrchestratorContextSessionsResponse>(
      '/api/v1/studio/orchestrator/sessions',
    );
  }

  /**
   * Operator archive for one chat session. The Task Server persists
   * `archivedAt`; a later turn in the same context clears it again.
   */
  setOrchestratorContextArchived(contextKey: string, archived: boolean) {
    return this.http.post<import('../features/orchestrator').OrchestratorContextSession>(
      '/api/v1/studio/orchestrator/sessions/archive',
      { contextKey, archived },
    );
  }

  /**
   * Read the compact ORCH-1 application digest for one multichat context.
   * Every context shape has its own literal route (AGT-2983): the Task Server
   * serves `global`, `project:{projectId}` and `task:{projectId}/{taskKey}`,
   * and the Studio connector forwards exactly those shapes. A Dossier
   * (`workbench:`) digest composes the local repository's Dossier descriptors,
   * so it stays a dev-seat read like the other workbench routes.
   */
  getOrchestratorContextDigest(contextKey: string) {
    const context = orchestratorDigestContext(contextKey);
    if (!context) return invalidOrchestratorContextKey<OrchestratorContextDigest>();
    // Named after the route parameters they fill: routes.json and the
    // connector read these names from the call sites below.
    const { projectId, key: taskKey, key: workbenchKey } = context;
    switch (context.kind) {
      case 'global':
        return this.http.get<OrchestratorContextDigest>('/api/v1/studio/orchestrator/context/global');
      case 'project':
        return this.http.get<OrchestratorContextDigest>(
          `/api/v1/studio/orchestrator/context/project:${encodeURIComponent(projectId)}`);
      case 'task':
        return this.http.get<OrchestratorContextDigest>(
          `/api/v1/studio/orchestrator/context/task:${encodeURIComponent(projectId)}/${encodeURIComponent(taskKey)}`);
      case 'workbench':
        return this.http.get<OrchestratorContextDigest>(
          `/api/orchestrator/context/workbench:${encodeURIComponent(projectId)}/${encodeURIComponent(workbenchKey)}`);
    }
  }

  /**
   * Rebuild one context digest on demand. Unlike the cheap read path this
   * explicitly asks the backend to re-probe quota before assembling it. The
   * routes mirror {@link getOrchestratorContextDigest} with a `/refresh` tail.
   */
  refreshOrchestratorContextDigest(contextKey: string) {
    const context = orchestratorDigestContext(contextKey);
    if (!context) return invalidOrchestratorContextKey<OrchestratorContextDigest>();
    const { projectId, key: taskKey, key: workbenchKey } = context;
    switch (context.kind) {
      case 'global':
        return this.http.post<OrchestratorContextDigest>('/api/v1/studio/orchestrator/context/global/refresh', null);
      case 'project':
        return this.http.post<OrchestratorContextDigest>(
          `/api/v1/studio/orchestrator/context/project:${encodeURIComponent(projectId)}/refresh`, null);
      case 'task':
        return this.http.post<OrchestratorContextDigest>(
          `/api/v1/studio/orchestrator/context/task:${encodeURIComponent(projectId)}/${encodeURIComponent(taskKey)}/refresh`, null);
      case 'workbench':
        return this.http.post<OrchestratorContextDigest>(
          `/api/orchestrator/context/workbench:${encodeURIComponent(projectId)}/${encodeURIComponent(workbenchKey)}/refresh`, null);
    }
  }

  // Cycle 10d: token-aggregate endpoints moved to TokensApiService
  // (`features/tokens/services/`). Caller migration:
  // `inject(TokensApiService)` instead of `inject(TaskService)` + the
  // method names stay identical. Methods covered: getTokenSummary,
  // getTokenSummaryAggregate, getTokenSummaryAggregateCached,
  // getAdHocUsage, getWorkspaceTokensTimeline.

  /**
   * Project Token Usage panel (slice 8 of the quality-system mockup).
   * Lifetime + last-24h totals plus the Job / Supporting / Orchestrator
   * category split.
   */
  getProjectTokenUsageSummary(projectName: string) {
    return this.http.get<ProjectTokenUsageSummary>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/token-usage/summary`,
    );
  }

  /** Operator Overview throughput, archive-inclusive through lane history. */
  getProjectThroughput(projectName: string) {
    return this.http.get<ProjectThroughputSummary>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/throughput`,
    );
  }

  getProjectVisualEvidence(projectName: string, refresh = false) {
    return this.http.get<ProjectVisualEvidenceQueue>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/visual-evidence`,
      { params: refresh ? { refresh: 'true' } : undefined },
    );
  }

  acknowledgeProjectVisualEvidence(projectName: string, itemId: string) {
    return this.http.post<ProjectVisualEvidenceItem>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/visual-evidence/${encodeURIComponent(itemId)}/acknowledge`,
      {},
    );
  }

  /** Shared DEP-1 read model: latest stable deploy plus current pending delta. */
  getProjectDeploymentSummary(projectName: string) {
    return this.http.get<ProjectDeploymentSummary>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/deployment/summary`,
    );
  }

  getProjectEnvironments(projectName: string) {
    return this.http.get<ProjectEnvironments>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/environments`);
  }

  decideProjectPromotion(projectName: string, artifact: string, approve: boolean) {
    const action = approve ? 'approve' : 'reject';
    return this.http.post<void>(`${this.baseUrl}/projects/${encodeURIComponent(projectName)}/environments/promotions/${action}`, { artifact });
  }

  compileProjectDeployment(projectName: string, prompt: string) {
    return this.http.post<CompiledDeploymentPrompt>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/deployment/compile`,
      { prompt },
    );
  }

  /**
   * Per-job × per-day heatmap. `days` accepts up to 90; the backend
   * silently snaps out-of-range values to {1..90}.
   */
  getProjectTokenUsageHeatmap(projectName: string, days = 30) {
    const params = new HttpParams().set('days', String(days));
    return this.http.get<ProjectTokenHeatmap>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/token-usage/heatmap`,
      { params },
    );
  }

  /**
   * Top N jobs by total tokens for the panel's "expensive jobs" list.
   * `limit` defaults to 10, capped at 50.
   */
  getProjectExpensiveJobs(projectName: string, limit = 10) {
    const params = new HttpParams().set('limit', String(limit));
    return this.http.get<ProjectExpensiveJobsResponse>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/token-usage/expensive`,
      { params },
    );
  }

  /**
   * Per-run breakdown for one job: every orchestrator call attributed to
   * the job, with deltas vs. the previous call. Drives the drill-down.
   */
  getProjectJobTokenDetail(projectName: string, jobId: string) {
    return this.http.get<ProjectJobTokenDetail>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/token-usage/job/${encodeURIComponent(jobId)}`,
    );
  }

  /**
   * Per-step-kind pipeline cost over time: the "how it develops" trend.
   * Folds every task's pipeline-execution.json into a per-day series per
   * step kind. `days` defaults to 30, capped at 180 by the backend.
   */
  getProjectPipelineCost(projectName: string, days = 30) {
    const params = new HttpParams().set('days', String(days));
    return this.http.get<ProjectPipelineCostTimeline>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/token-usage/pipeline-cost`,
      { params },
    );
  }

  getProjectReviewObservations(projectName: string) {
    return this.http.get<ReviewObservationReport>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/token-usage/review-observations`,
    );
  }

  /**
   * Per-job screenshot listing. Walks `<job>/results/` (recursive),
   * captioned by spec/folder, with pass/fail status from the
   * Playwright harvest index when available. Drives the protocol
   * pane's screenshot strip.
   */
  getJobScreenshots(jobId: string, watchPath?: string | null) {
    let params = new HttpParams();
    if (watchPath) params = params.set('watchPath', watchPath);
    return this.http.get<TaskScreenshotsResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/screenshots`,
      { params },
    );
  }

  /** Matching before and after pictures of a card, with their marks (AGT-5597). */
  getPicturePairs(jobId: string, watchPath?: string | null) {
    return this.http.get<TaskPicturePairsResponse>(
      `${this.baseUrl}/tasks/${encodeURIComponent(jobId)}/picture-pairs`,
      this.withWatchPath(watchPath ?? undefined),
    );
  }

  /**
   * Workspace-wide visual evidence reel: every `<job>/results/`
   * screenshot whose mtime falls inside the requested window,
   * newest-first. Optionally narrowed to a single project name.
   */
  getWorkspaceScreenshots(windowHours: number, projectFilter?: string | null) {
    let params = new HttpParams().set('windowHours', String(windowHours));
    if (projectFilter) params = params.set('projectFilter', projectFilter);
    return this.http.get<WorkspaceScreenshotsResponse>(`${this.baseUrl}/workspace/screenshots`, {
      params,
    });
  }

  /**
   * Workspace-level executive summary for the requested window
   * (`GET /api/workspace/summary?windowHours=N`): per-project activity,
   * severity-ranked top decisions, crash evidence, and open human
   * decisions. Read-only; every row references a record on disk.
   */
  getWorkspaceSummary(windowHours: number) {
    const params = new HttpParams().set('windowHours', String(windowHours));
    return this.http.get<ExecutiveSummaryResponse>(`${this.baseUrl}/workspace/summary`, { params });
  }

  /**
   * Read the Task Server-owned per-project Orchestrator Chat transcript.
   * The legacy project JSONL is a migration source, not active authority.
   */
  getOrchestratorChat(projectName: string) {
    return this.http.get<OrchestratorChatResponse>(
      `/api/v1/studio/runner/${encodeURIComponent(projectName)}/orchestrator-chat`,
    );
  }

  /**
   * MC-2 (Concept §4): read the transcript for a specific navigation context.
   * The side sheet derives a `project:<PROJ>` or `task:<PROJ>/<KEY>` context
   * key from where the operator is (board vs. task page); this hits
   * `GET /api/runner/{contextKey}/orchestrator-chat` so a pinned task and the
   * board no longer share one history. Reading a task context materializes it
   * in the central managed-context list without changing Task Activity. A
   * `project:` context resolves to the canonical project transcript.
   */
  getOrchestratorChatByContext(contextKey: string) {
    return this.http.get<OrchestratorChatResponse>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat`,
    );
  }

  getRemoteChatWorkStatus(projectName: string, contextKey: string) {
    return this.http.get<{
      state: 'queued' | 'running';
      runnerId: string;
      hostName: string | null;
      queuedAt: string;
      startedAt: string | null;
      reason: string | null;
      queuePosition?: number | null;
    } | null>(`${this.baseUrl}/runner/project-chat/status`, {
      params: { projectName, contextKey },
    });
  }

  /**
   * Send a user message to the project's orchestrator chat. The backend
   * persists both turns and the context receipt on the Task Server, then
   * returns the orchestrator's reply turn.
   */
  sendOrchestratorChat(
    projectName: string,
    body: {
      text: string;
      attachments?: {
        alt: string;
        relativePath: string;
        inlineBase64?: string | null;
        mimeType?: string | null;
      }[];
      navigationContext?: import('../features/orchestrator').ChatNavigationContext | null;
      contextEnvelope?: import('../features/orchestrator').OrchestratorContextEnvelope | null;
      model?: string | null;
      thinkingLevel?: string | null;
      selectionSource?: 'explicit' | 'inherited';
    },
  ) {
    return this.http.post<{
      project: string;
      reply: OrchestratorChatTurn;
      executionContext?: import('../features/orchestrator').ChatExecutionContext | null;
    }>(
      `/api/v1/studio/runner/${encodeURIComponent(projectName)}/orchestrator-chat`,
      body,
    );
  }

  /**
   * MC-2 (Concept §4): send a user message scoped to a navigation context.
   * Since CH-3 the send goes through the streamed turns route of CH-1,
   * `POST /api/runner/{contextKey}/orchestrator-chat/turns`, which answers
   * `202` with the turn id before the model finishes. The turn's steps and
   * text then arrive as `orchestratorChatTurnEvent` on the hub and through
   * {@link getOrchestratorChatTurnEvents}; the reply is stored in the
   * context's own thread exactly as the synchronous route stores it.
   */
  /**
   * CH-11: store one composer attachment under the project's
   * `.orchestrator/chat-attachments/` (PNG, JPEG or WebP up to 5 MB, text up
   * to 200 KB). The returned `relativePath` goes into the send body's
   * `attachments` (images) or a `chat-attachment` context reference (text).
   */
  uploadOrchestratorChatAttachment(projectName: string, file: Blob, fileName: string) {
    const form = new FormData();
    form.append('file', file, fileName);
    return this.http.post<{ fileName: string; relativePath: string; url: string }>(
      `${this.baseUrl}/runner/${encodeURIComponent(projectName)}/orchestrator-chat/attachments`, form);
  }

  /** The CLIs, models and efforts the Orchestrator chat may use (CH-10). */
  getOrchestratorChatModelAllowList() {
    return this.http.get<import('../features/orchestrator').ChatModelAllowList>(
      `${this.baseUrl}/runner/orchestrator-chat/model-allow-list`);
  }

  /** AGT-5166: the model one conversation was switched to, or null when it follows the member. */
  getOrchestratorChatModelOverride(contextKey: string) {
    return this.http.get<import('../features/orchestrator').OrchestratorChatModelOverride>(
      `${this.baseUrl}/orchestrator/sessions/chat-model`, { params: { contextKey } });
  }

  /** Store the conversation's model switch; null clears it, so the member's chat model applies again. */
  setOrchestratorChatModelOverride(contextKey: string,
    route: import('../features/orchestrator').ChatModelRoute | null) {
    return this.http.post<import('../features/orchestrator').OrchestratorChatModelOverride>(
      `${this.baseUrl}/orchestrator/sessions/chat-model`, { contextKey, ...(route ?? {}) });
  }

  sendOrchestratorChatByContext(
    contextKey: string,
    body: {
      text: string;
      attachments?: {
        alt: string;
        relativePath: string;
        inlineBase64?: string | null;
        mimeType?: string | null;
      }[];
      navigationContext?: import('../features/orchestrator').ChatNavigationContext | null;
      contextEnvelope?: import('../features/orchestrator').OrchestratorContextEnvelope | null;
      /** CH-10: the CLI of the chosen model; the backend checks it against the chat model allow-list. */
      cliType?: string | null;
      model?: string | null;
      thinkingLevel?: string | null;
      selectionSource?: 'explicit' | 'inherited';
      /** CH-9: the structured answer to an earlier question this message carries. */
      answer?: import('../features/orchestrator').ChatQuestionAnswer | null;
      /** AGT-5099: the recipient chosen in the composer; a null `instanceId` is the Studio chat. */
      recipient?: { instanceId: string | null };
      /** AGT-5102: confirms the handover offer of this reply turn; the offered member answers. */
      handover?: { turnId: string };
      /** AGT-5437: an artifact request; the turn runs in its own process and may store files. */
      artifact?: boolean;
    },
  ) {
    return this.http.post<OrchestratorChatTurnAccepted>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/turns`,
      body,
    );
  }

  /** AGT-5098: who would answer this draft in the context, without sending it. */
  previewOrchestratorChatRecipient(contextKey: string, text: string) {
    return this.http.post<ChatRecipientResponse>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/recipient`,
      { text },
    );
  }

  /** AGT-5103: giver, dispute decider, turn count and estimated cost of a second opinion, before it starts. */
  previewChatOpinion(contextKey: string,
    body: { turnId?: string; text?: string; recipient?: { instanceId: string | null } }) {
    return this.http.post<ChatOpinionPreview>(this.chatOpinionsUrl(contextKey) + '/preview', body);
  }

  /** Ask for a second opinion on a stored member answer, or continue an interrupted one. */
  startChatOpinion(contextKey: string, turnId: string, decisionId?: string) {
    return this.http.post<ChatOpinionAccepted>(this.chatOpinionsUrl(contextKey), { turnId, decisionId });
  }

  /** Send a new question to its member and to the second-opinion giver at the same time. */
  askWithSecondOpinion(contextKey: string, body: Parameters<TaskService['sendOrchestratorChatByContext']>[1]) {
    return this.http.post<ChatOpinionAccepted>(this.chatOpinionsUrl(contextKey) + '/ask', body);
  }

  /** The owner's own choice for a finished exchange; the coordinator records it as an override. */
  overrideChatOpinion(contextKey: string, decisionId: string,
    body: { expectedSteps: number; choice: string; reason: string }) {
    return this.http.post<ChatOpinionAccepted>(
      `${this.chatOpinionsUrl(contextKey)}/${encodeURIComponent(decisionId)}/override`, body);
  }

  private chatOpinionsUrl(contextKey: string): string {
    return `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/opinions`;
  }

  /** Replay a streamed turn's events whose `seq` is greater than `after` (CH-1). */
  getOrchestratorChatTurnEvents(contextKey: string, turnId: string, after: number) {
    return this.http.get<OrchestratorChatTurnEventPage>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/turns/${encodeURIComponent(turnId)}/events`,
      { params: { after: String(after) } },
    );
  }

  /**
   * Approve, reject or undo one chat action proposal (CH-7):
   * `POST /api/runner/{contextKey}/orchestrator-chat/proposals/{id}/{decision}`.
   * Approve executes the action as the calling person through the board's
   * own route; a repeated approval returns the stored outcome.
   */
  decideChatActionProposal(contextKey: string, proposalId: string, decision: 'approve' | 'reject' | 'undo',
    headers: Record<string, string> = {}) {
    return this.http.post<import('../features/orchestrator').ChatActionResponse>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/proposals/${encodeURIComponent(proposalId)}/${decision}`,
      {}, { headers },
    );
  }

  /**
   * Run a composer directive the person typed (the `/bug` workflow, CH-7):
   * `POST /api/runner/{contextKey}/orchestrator-chat/actions`. It creates the
   * card through the same execution path as an approved chat proposal.
   */
  runChatDirectiveAction(
    contextKey: string,
    body: { kind: 'card.create' | 'team.edit'; args: Record<string, unknown>; rationale?: string | null },
  ) {
    return this.http.post<import('../features/orchestrator').ChatActionResponse>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/actions`,
      body,
    );
  }

  /**
   * The Publish button of an inline Draft (CH-8): stores a `document.publish`
   * proposal on the reply turn that created the Draft. It runs only after
   * Approve, like every publication (decision CH-D3 option A).
   */
  proposeChatDocumentPublish(contextKey: string, turnId: string, document: string) {
    return this.http.post<import('../features/orchestrator').ChatActionResponse>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/actions`,
      { kind: 'document.publish', args: { document }, turnId, rationale: 'Publish button on the Draft in chat.' },
    );
  }

  /** Stop a streamed turn; the backend keeps the answer text seen so far (CH-1). */
  stopOrchestratorChatTurn(contextKey: string, turnId: string) {
    return this.http.post<OrchestratorChatTurnAccepted>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/turns/${encodeURIComponent(turnId)}/stop`,
      {},
    );
  }

  morningTeamQuestion(chat: string, command?: TeamQuestionCommand) {
    const url = `${this.baseUrl}/runner/${orchestratorContextChatSegment(chat)}/orchestrator-chat/team-question`;
    return command ? this.http.post<{ question: TeamQuestion }>(url, command) : this.http.get<{ question: TeamQuestion | null }>(url);
  }

  /** Queued follow-ups of a context, oldest first, and its running turn (CH-6). */
  listOrchestratorChatFollowUps(contextKey: string) {
    return this.http.get<OrchestratorChatFollowUpList>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/follow-ups`);
  }

  /**
   * Queue a message typed while a turn runs (CH-6). Takes the same body as
   * {@link sendOrchestratorChatByContext}. When no turn runs any more the
   * queue goes out at once and the answer names the started turn.
   */
  queueOrchestratorChatFollowUp(contextKey: string, body: Parameters<TaskService['sendOrchestratorChatByContext']>[1]) {
    return this.http.post<OrchestratorChatFollowUpQueued>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/follow-ups`, body);
  }

  /**
   * Enter while a turn runs (TM-12): the running turn's CLI session takes the
   * message when it can steer; otherwise it joins the queue like
   * {@link queueOrchestratorChatFollowUp}. The item carries the delivery state.
   */
  steerOrchestratorChatFollowUp(contextKey: string, body: Parameters<TaskService['sendOrchestratorChatByContext']>[1]) {
    return this.http.post<OrchestratorChatFollowUpQueued>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/follow-ups/steer`, body);
  }

  editOrchestratorChatFollowUp(contextKey: string, id: string, text: string) {
    return this.http.put<unknown>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/follow-ups/${encodeURIComponent(id)}`,
      { text });
  }

  removeOrchestratorChatFollowUp(contextKey: string, id: string) {
    return this.http.delete<void>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/follow-ups/${encodeURIComponent(id)}`);
  }

  /**
   * Send now (CH-6/TM-12): steer a session turn, or stop a one-shot turn and start one turn with its
   * partial answer, finished steps, the other queued messages and this one.
   * When the running turn's CLI session steers (TM-12), the message goes into
   * that turn without a stop and `turnId` names the running turn.
   */
  sendOrchestratorChatFollowUpNow(contextKey: string, id: string) {
    return this.http.post<OrchestratorChatSendNowAccepted>(
      `${this.baseUrl}/runner/${orchestratorContextChatSegment(contextKey)}/orchestrator-chat/follow-ups/${encodeURIComponent(id)}/send-now`,
      {});
  }

  /**
   * One-shot Haiku call that turns a free-text prompt into a short
   * imperative English title. Drives the "Generate" button on the
   * Create-task dialog. Returns immediately when the prompt is empty.
   */
  generateTaskTitle(prompt: string) {
    return this.http.post<{ title: string }>(`${this.baseUrl}/title/generate`, { prompt });
  }

  /**
   * One-shot Haiku call that returns three artefacts derived from the
   * user's free-text prompt: a refined prompt, a one-line intent, and
   * up to five topical tags. Drives the "Enhance" button on the
   * Create-task dialog. Pure preview - no side effects.
   */
  enhancePrompt(prompt: string) {
    return this.http.post<{ refinedPrompt: string; intent: string; tags: string[] }>(
      `${this.baseUrl}/prompt/enhance`,
      { prompt },
    );
  }

  /**
   * Override an orchestrator decision. Appends an intervention entry to
   * the feed, and (when `jobId` is provided) routes `newDirection`
   * through the Continue path as a Steer-mode follow-up.
   */
  overrideOrchestratorEntry(
    projectName: string,
    body: { originalTs: string; jobId: string; newDirection: string },
  ) {
    return this.http.post<{ applied: boolean; error?: string; note?: string }>(
      `${this.baseUrl}/runner/${encodeURIComponent(projectName)}/orchestrator-log/override`,
      body,
    );
  }

  setRunnerMode(projectName: string, mode: string) {
    return this.http.put(`${this.baseUrl}/runner/${encodeURIComponent(projectName)}/mode`, {
      mode,
    });
  }

  setProjectPickupMode(projectName: string, pickupMode: 'auto' | 'manual' | 'paused') {
    return this.http.put<{ pickupMode: 'auto' | 'manual' | 'paused' }>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/execution-runner`,
      { pickupMode },
    );
  }

  recordProjectPickupMode(projectName: string, pickupMode: 'auto' | 'manual' | 'paused'): void {
    this.projectPickupModeRevision++;
    this.projectPickupModes.update(current => ({ ...current, [projectName]: pickupMode }));
  }

  startRunner(projectName: string) {
    return this.http.post(`${this.baseUrl}/runner/${encodeURIComponent(projectName)}/start`, {});
  }

  stopRunner(projectName: string) {
    return this.http.post(`${this.baseUrl}/runner/${encodeURIComponent(projectName)}/stop`, {});
  }

  refreshRunnerStatus(silent = false): void {
    if (!this.shellAccess.operator()) return;
    if (!this.runnerRefreshQueue.tryStart(silent)) return;

    this.getRunnerStatus().pipe(
      finalize(() => this.finishRunnerRefresh()),
    ).subscribe({
      next: (status) => {
        this.runnerStatus.set(status);
        this.runnerRead.succeed();
      },
      error: (err) => {
        this.runnerRead.fail();
        if (!silent && !(err instanceof HttpErrorResponse && err.status === 403)) {
          this.errorDialog.show(err, {
            title: 'Failed to load runner status',
            fallbackMessage: 'Failed to load runner status',
            source: 'Runner status',
          });
        }
      },
    });
  }

  private finishRunnerRefresh(): void {
    const queuedSilent = this.runnerRefreshQueue.finish();
    if (queuedSilent !== null) this.refreshRunnerStatus(queuedSilent);
  }

  startLiveUpdates(intervalMs = 2000): void {
    if (this.liveUpdateTimer) {
      return;
    }

    // F35: prime the lane-strategy store immediately so the board shows the
    // right indicator on first paint, then refresh it on a slow cadence.
    if (this.shellAccess.operator()) this.refreshLaneSortStrategies();

    // Primary path: react to mutation pushes the instant they arrive.
    this.startPushUpdates();

    // Fallback heartbeat: reconciles any drift and keeps the board live if the
    // socket is down. Callers can request a faster cadence, but never slower
    // than the heartbeat — the point of push is that 2 s polling is no longer
    // needed.
    const heartbeatMs = Math.max(intervalMs, TaskService.HEARTBEAT_MS);
    this.liveUpdateTimer = setInterval(() => {
      if (typeof document !== 'undefined' && document.hidden) {
        return;
      }

      this.refresh(true);

      // Sort strategy changes rarely; refresh it every other heartbeat.
      this.laneSortStrategyTick = (this.laneSortStrategyTick + 1) % 2;
      if (this.laneSortStrategyTick === 0) {
        if (this.shellAccess.operator()) this.refreshLaneSortStrategies();
      }
    }, heartbeatMs);
  }

  stopLiveUpdates(): void {
    if (this.liveUpdateTimer) {
      clearInterval(this.liveUpdateTimer);
      this.liveUpdateTimer = null;
    }
    if (this.pushRefreshHandle) {
      clearTimeout(this.pushRefreshHandle);
      this.pushRefreshHandle = null;
    }
    this.jobsHub.stop();
    this.hubConnected = false;
  }

  /**
   * Wire the `/hubs/v1/studio` push events into the board signals.
   *
   * Two delivery shapes:
   *  - Unambiguous, self-contained payloads (create / update carry the full
   *    {@link TaskInfo}; delete carries id+watchPath) are applied to the local
   *    signals directly — zero round-trip, sub-100 ms cross-tab updates.
   *  - Events without enough payload to patch a single row (move carries no
   *    watchPath; reorder/bulk are inherently "re-pull" signals) trigger one
   *    debounced silent re-fetch, which still lands well under 1 s.
   *
   * Optimistic safety: the local-delta helpers are idempotent and keyed by
   * `watchPath::id`, so a push that echoes the caller's own mutation is a
   * no-op rather than a double-apply. The silent re-fetch path runs through
   * {@link refresh}, which already rejects responses during the optimistic
   * grace window, so an in-flight drag is never clobbered by its own echo.
   *
   * `runnerStatusChanged` and CLI start/finish are bridged too: with the board
   * poll slowed to a heartbeat, these keep the per-card execution badge and
   * the project running-cue as responsive as they were under 2 s polling.
   */
  private startPushUpdates(): void {
    this.jobsHub.start({
      jobCreated: (info) => this.upsertJobLocal(info),
      jobUpdated: (info) => this.upsertJobLocal(info),
      jobDeleted: (e) => this.removeJobLocal(e.id, e.watchPath),
      jobMoved: (e) => {
        this.taskEventSubject.next({ kind: 'moved', id: e.id });
        this.scheduleSilentRefresh();
      },
      jobsReordered: () => this.scheduleSilentRefresh(),
      jobsBulkChanged: () => {
        this.taskEventSubject.next({ kind: 'bulk' });
        this.scheduleSilentRefresh();
      },
      // Quiet, immediate stamp update from the push payload itself (no round
      // trip needed to know the index moved forward), plus a silent re-pull
      // so the merge/integration/publish/test-run signals that repository's
      // cards carry catch up to the new snapshot.
      gitStateChanged: (e) => {
        this.gitStateAt.update((current) =>
          !current || new Date(e.gitStateAt) > new Date(current) ? e.gitStateAt : current);
        this.scheduleSilentRefresh();
      },
      runnerStatusChanged: () => { if (this.shellAccess.operator()) this.refreshRunnerStatus(true); },
      cliStarted: () => this.scheduleSilentRefresh(),
      cliFinished: () => this.scheduleSilentRefresh(),
      // Every reconnect: re-pull the board so anything emitted while the
      // socket was down is reconciled. The first connect of a page follows the
      // board read it just made, so it does not repeat it (AGT-5641); the
      // heartbeat reconciles a change that fell between the two.
      reconnected: () => {
        this.taskEventSubject.next({ kind: 'reconnected' });
        const first = !this.hubConnected;
        this.hubConnected = true;
        if (!first || !this.boardReadIsRecent()) this.refresh(true);
      },
    });
  }

  /** True while the first board read runs, and shortly after it answered. */
  private boardReadIsRecent(): boolean {
    const at = this.boardRead.loadedAt();
    return at === null ? this.boardRead.state() === 'not-loaded' : Date.now() - at < TaskService.FIRST_CONNECT_MS;
  }

  /** Coalesce a burst of push events into a single silent board re-fetch. */
  private scheduleSilentRefresh(): void {
    if (this.pushRefreshHandle) return;
    this.pushRefreshHandle = setTimeout(() => {
      this.pushRefreshHandle = null;
      this.refresh(true);
    }, TaskService.PUSH_DEBOUNCE_MS);
  }

  private advanceBoardRevision(): void {
    this.boardRevision++;
    this.groupedETag = null;
  }

  /**
   * Insert-or-update a single task in the local `jobs` + `grouped` signals,
   * keyed by `watchPath::id`. Removes the row from whatever lane currently
   * holds it and re-inserts it into the lane for its `state`, ordered by the
   * same per-project lane strategy as the grouped endpoint (AGT-3587), so a
   * push never reorders unrelated cards across projects. Idempotent.
   */
  private upsertJobLocal(info: TaskInfo): void {
    if (!info || !info.id) return;
    this.advanceBoardRevision();
    // A pushed card is published without the grouped snapshot pass, so restore
    // the values a board card may leave out here as well.
    info.taskKey ||= `${info.watchPath}::${info.id}`;
    restoreBoardCardDefaults(info);
    const key = `${info.watchPath}::${info.id}`;

    const flat = this.jobs();
    const idx = flat.findIndex((j) => `${j.watchPath}::${j.id}` === key);
    if (idx >= 0) {
      const next = flat.slice();
      next[idx] = info;
      this.jobs.set(next);
    } else {
      this.jobs.set([...flat, info]);
    }

    const lane = STATE_TO_LANE[info.state];
    const current = this.grouped();
    const next: GroupedJobs = { ...current };
    for (const k of Object.keys(next) as LaneKey[]) {
      const list = next[k] ?? [];
      const filtered = list.filter((j) => `${j.watchPath}::${j.id}` !== key);
      if (filtered.length !== list.length) next[k] = filtered;
    }
    if (lane) {
      next[lane] = sortLaneLikeBoard([...(next[lane] ?? []), info], info.state, this.laneSortStrategies());
    }
    this.grouped.set(next);
    this.taskEventSubject.next({ kind: 'upserted', info });
  }

  /** Remove a task from the local `jobs` + `grouped` signals. Idempotent. */
  private removeJobLocal(jobId: string, watchPath: string): void {
    // An in-flight snapshot may still contain a task the board has never seen.
    this.advanceBoardRevision();
    const key = `${watchPath}::${jobId}`;
    const flat = this.jobs();
    const nextFlat = flat.filter((j) => `${j.watchPath}::${j.id}` !== key);
    if (nextFlat.length !== flat.length) this.jobs.set(nextFlat);

    const current = this.grouped();
    const next: GroupedJobs = { ...current };
    let changed = false;
    for (const k of Object.keys(next) as LaneKey[]) {
      const list = next[k] ?? [];
      const filtered = list.filter((j) => `${j.watchPath}::${j.id}` !== key);
      if (filtered.length !== list.length) {
        next[k] = filtered;
        changed = true;
      }
    }
    if (changed) this.grouped.set(next);
    this.taskEventSubject.next({ kind: 'deleted', id: jobId, taskKey: key });
  }

  // CLI settings
  getCliSettings() {
    return this.http.get<CliSettings>(`${this.baseUrl}/settings/cli`);
  }

  setCliPath(path: string) {
    return this.http.put<CliSettings>(`${this.baseUrl}/settings/cli`, { path });
  }

  testCliPath(path: string) {
    return this.http.post<CliSettings>(`${this.baseUrl}/settings/cli/test`, { path });
  }

  setGitHubToken(token: string) {
    return this.http.put<CliSettings>(`${this.baseUrl}/settings/cli/token`, { token });
  }
}

function parseResultHistoryLegacyState(value: string | null): ResultHistoryLegacyState {
  return value === 'pending' || value === 'failed' ? value : 'complete';
}

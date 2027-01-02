/**
 * Cycle 9 orchestrator feature models. Lifted out of `models/job.model.ts`
 * per ADR-0034. Re-exported from the legacy file so existing imports
 * keep working; new code should import from this feature folder.
 *
 * Covers the per-project orchestrator log feed, the long-lived
 * orchestrator session, and the orchestrator chat (manager-style
 * conversation alongside the agent runs).
 */

/**
 * One entry in the orchestrator log feed for a project. Mirrors backend
 * `OrchestratorLogEntry`. Kinds: decision / action / observation /
 * intervention. Topics group entries in the UI feed.
 */
import type { CardFocus } from '../../../models/card-focus.model';
import type { ChangePreviewRequest } from '../../change-impact';

export interface OrchestratorLogEntry {
  /**
   * Present on workspace-wide feed responses. Null for a Watcher finding
   * that is not attributable to one project (e.g. a CLI-wide quota probe
   * issue) - see orchestrator-waechter dossier §4a "workspace health events
   * alone use project: null".
   */
  project?: string | null;
  watchPath?: string | null;
  ts: string;
  kind: 'alert' | 'decision' | 'action' | 'observation' | 'intervention' | 'owner_action';
  dossierId?: string | null;
  decisionId?: string | null;
  topic: string;
  summary: string;
  reasoning?: string | null;
  testingUndoSequence?: number | null;
  stall?: {
    subject: string;
    severity: string;
    sinceUtc: string | null;
    blockedCount: number;
    affectedCards: string[];
    suggestedAction: string | null;
    evidence: Record<string, string>;
  } | null;
  jobId?: string | null;
  commandId?: string | null;
  attemptId?: string | null;
  incidentId?: string | null;
  settlementId?: string | null;
  tokenUsage?: OrchestratorTokenUsage | null;
  queuedAt?: string | null;
  startedAt?: string | null;
  finishedAt?: string | null;
  userOverride?: { at: string; newDirection: string } | null;
  /** AGT-5413: the list shortened `summary` or `reasoning`; `textId` names the full text. */
  truncated?: boolean;
  textId?: string;
  /** ED-11: present on a Magazine owner-attention row. */
  magazine?: MagazineOwnerAttention | null;
}

/**
 * The Magazine article revision a Feed row cites because it asks the owner to
 * act. Mirrors backend `MagazineOwnerAttentionLink`. `status` is `open` only
 * while the request is actionable; the article remains the authority.
 */
export interface MagazineOwnerAttention {
  eventId: string;
  scope: string;
  slug: string;
  revision: number;
  currentRevision: number;
  title: string;
  score: number | null;
  ownerItems: number;
  reason: 'first' | 'changed' | 'reopened';
  status: 'open' | 'superseded' | 'cleared' | 'archived';
  closedAtRevision: number | null;
}

export interface OrchestratorTokenUsage {
  model?: string | null;
  /** Optional AGT-2055 attribution; older event writers omit it. */
  thinkingLevel?: string | null;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
}

export interface OrchestratorLogResponse {
  project: string;
  entries: OrchestratorLogEntry[];
}

export interface GlobalOrchestratorFeedResponse {
  entries: OrchestratorLogEntry[];
  ownerEntries?: OrchestratorLogEntry[];
  /** ED-11: scope-checked Magazine owner-attention rows, newest first. */
  magazineEntries?: OrchestratorLogEntry[];
  teamEntries?: OrchestratorLogEntry[];
}

export interface OperationalStallCase {
  id: string;
  project: string;
  subject: string;
  severity: string;
  sinceUtc?: string | null;
  lastSummary?: string;
  blockedCount?: number;
  suggestedAction?: string | null;
  affectedCards: string[];
}

export interface OrchestratorSession {
  sessionId: string;
  model: string;
  bootedAt: string;
  bootPromptPreview: string;
  bootReplyPreview: string;
  cumulativeInputTokens: number;
  cumulativeOutputTokens: number;
  cumulativeCacheReadTokens: number;
  cumulativeCacheCreationTokens: number;
  calls: number;
  lastUsedAt: string;
  lastError?: string | null;
}

export interface OrchestratorSessionResponse {
  project: string;
  session: OrchestratorSession | null;
}

export interface OrchestratorContextSession {
  contextKey: string;
  kind: 'global' | 'project' | 'workbench' | 'task';
  projectId: string | null;
  taskKey: string | null;
  /** Dossier (Workbench) catalogue key, e.g. `AGT-W43`, for a workbench-kind session. */
  workbenchKey?: string | null;
  createdAt?: string;
  updatedAt: string;
  lastUsedAt?: string;
  model: string | null;
  cumulativeInputTokens: number;
  cumulativeOutputTokens: number;
  cumulativeCacheReadTokens: number;
  cumulativeCacheCreationTokens: number;
  runtimeStatus: 'idle' | 'active' | 'queued' | 'parked';
  queuePosition: number;
  calls?: number;
  /** Persisted turn count; a session without turns is not listed in the Chats panel. */
  turnCount?: number;
  /** Set automatically while the session's task sits in `7-archive`. */
  hiddenAt?: string | null;
  /** Set by the operator through the Chats panel; a new turn clears it. */
  archivedAt?: string | null;
  /** Short Task Server-owned preview of the latest user intent. */
  summary?: string | null;
}

export interface OrchestratorContextSessionsResponse {
  sessions: OrchestratorContextSession[];
}

export type OrchestratorContextDigestSourceName =
  | 'lanes'
  | 'transitions'
  | 'runs'
  | 'quota'
  | 'publishTargets'
  | 'health'
  | 'decisionJournal';

/** One source used to assemble the compact ORCH-1 read-context digest. */
export interface OrchestratorContextDigestSource {
  name: OrchestratorContextDigestSourceName;
  status: 'ok' | 'empty' | 'degraded' | 'unavailable';
  capturedAt: string | null;
  detail: string | null;
}

/**
 * Compact, context-keyed application snapshot supplied to the orchestrator.
 * The backend assembles this from canonical board, run, quota, publishing,
 * health, and decision-journal sources so the frontend never has to merge a
 * potentially inconsistent prompt from its local stores.
 */
export interface OrchestratorContextDigest {
  contextKey: string;
  capturedAt: string;
  digest: string;
  sources: OrchestratorContextDigestSource[];
}

/**
 * One turn in the per-project orchestrator chat. Mirrors backend
 * `OrchestratorChatTurn`. Roles: 'user' for the human's messages,
 * 'orchestrator' for the model's replies. `errorMessage` is set on a
 * failed orchestrator turn so the UI can surface what went wrong without
 * losing the user's text.
 */
export interface OrchestratorChatSteeringMessage {
  id: string;
  at: string;
  text: string;
}

export interface OrchestratorChatTurn {
  steeringMessages?: OrchestratorChatSteeringMessage[];
  id: string;
  ts: string;
  role: 'user' | 'orchestrator';
  text: string;
  /** The model that ran the turn. */
  model?: string | null;
  /** The CLI that ran the turn. */
  cliType?: string | null;
  /** The model the turn was configured with; differs from `model` after a fallback (CH-10). */
  configuredModel?: string | null;
  tokenUsage?: OrchestratorTokenUsage | null;
  metadata?: StudioChatTurnMetadata | null;
  errorMessage?: string | null;
  contextReceipt?: OrchestratorContextReceipt | null;
  attachments?: OrchestratorChatAttachment[] | null;
  /** Typed action proposals of this reply (CH-7), attached by the backend on read. */
  proposals?: ChatActionProposal[] | null;
  decisions?: ChatDecision[] | null;
  noted?: { workspaceId: string; instanceId: string; noteIds: string[] } | null;
  /** Structured question of this reply from a fenced `studio-question` block (CH-9). */
  question?: ChatQuestion | null;
  /** The structured answer this user turn gave to an earlier question (CH-9). */
  answer?: ChatQuestionAnswer | null;
  /** The team member that answered (AGT-5098); absent on user turns and Studio chat replies. */
  memberInstanceId?: string | null;
  /** The member's handle with its leading `@`. */
  memberHandle?: string | null;
  memberName?: string | null;
  memberRole?: string | null;
  /** The picture the member has now (AGT-5549); absent without one. */
  memberPortraitUrl?: string | null;
  /** Why the member was selected, as a {@link ChatRecipientResponse} reason. */
  recipientReason?: string | null;
  /** The position a member's answer takes (AGT-5103). */
  verdict?: ChatVerdict | null;
  /** How certain an answer in the morning round is (AGT-5546); absent when it states no valid mark. */
  mark?: ChatAnswerMark | null;
  /** The second-opinion exchange this turn answers for (AGT-5103). */
  opinion?: ChatOpinionLink | null;
  /**
   * AGT-5102: on a member reply, the handover it offers; on a user turn, the
   * handover the person confirmed with that message.
   */
  handover?: ChatHandover | null;
}

/** Verdict of a member's answer, from its fenced `studio-verdict` block (backend `ChatVerdict`). */
export interface ChatVerdict {
  position: string;
  stance: 'yes' | 'no' | 'conditional';
  optionId?: string | null;
}

/** Mark of an answer in the morning round, from its fenced `studio-mark` block (backend `ChatAnswerMark`). */
interface ChatAnswerMark {
  mark: 'proven' | 'derived' | 'unknown';
  sources: { kind: 'card' | 'goal' | 'deploy' | 'report' | 'figure'; ref: string }[];
}

/** `turns` is the count of member turns the exchange reached with this one. */
interface ChatOpinionLink {
  /** A `notice` says why an exchange started no turn. */
  role: 'second-opinion' | 'dispute' | 'notice';
  questionTurnId: string;
  decisionId?: string | null;
  turns: number;
}

/** Answer of `POST .../orchestrator-chat/opinions/preview`: nothing has started yet. */
export interface ChatOpinionPreview {
  member: ChatRecipientMember | null;
  giver: ChatRecipientMember | null;
  disputeDecider: ChatRecipientMember | null;
  minTurns: number;
  maxTurns: number;
  /** Null when a member's model has no known price. */
  estimatedCost: { min: number; max: number; currency: string } | null;
  /** Why no second opinion can start here. */
  unavailable?: string | null;
}

/** `turnId` is the streamed first answer of an `ask`; `notice` says why no turn started. */
export interface ChatOpinionAccepted {
  contextKey: string;
  decisionId: string | null;
  turnId?: string | null;
  notice?: string | null;
}

export interface ChatOpinionAnswer {
  role: string;
  turnId: string | null;
  member: ChatRecipientMember | null;
  text: string;
  status: 'running' | 'done' | 'failed';
  blind: boolean;
  verdict: ChatVerdict | null;
}

/** One second-opinion exchange, projected from its decision record (backend `ChatOpinionGroup`). */
export interface ChatOpinionGroup {
  decisionId: string;
  /** `proposal`: the coordinator asked for the second opinion on a proposed action. */
  kind: 'answer' | 'proposal';
  questionTurnId: string;
  answerTurnId: string;
  question: string;
  at: string;
  /** `interrupted` exchanges continue from their recorded steps when asked again. */
  state: 'running' | 'interrupted' | 'done';
  opinions: ChatOpinionAnswer[];
  outcome: 'pending' | 'agree' | 'dissent';
  decision: ChatOpinionAnswer | null;
  choice: string | null;
  options: { id: string; label: string }[];
  expectedSteps: number;
  minTurns: number;
  maxTurns: number;
  canOverride: boolean;
  notice?: string | null;
  /** `replaces` is null when the members had left the decision to the owner. */
  overridden?: { choice: string; reason: string; at: string; lessonRecorded: boolean; replaces?: string | null } | null;
}

/** A handover between team members (backend `OrchestratorChatHandoverDto`). Handles keep their leading `@`. */
export interface ChatHandover {
  fromInstanceId: string;
  toInstanceId: string;
  reason: string;
  summary: string;
  fromHandle?: string | null;
  fromName?: string | null;
  toHandle?: string | null;
  toName?: string | null;
  /** The retired member the reply named when the offer went to its successor. */
  retiredHandle?: string | null;
}

/** A team member in the recipient preview (backend `ChatRecipient`). `handle` keeps its leading `@`. */
export interface ChatRecipientMember {
  instanceId: string;
  handle: string;
  name: string;
  role: string;
  /** Agent role id of the member, such as `quality-lead` (AGT-5860). */
  roleId?: string | null;
  /** AGT-5166: the route a chat with this member runs on unless the conversation is switched. */
  chatModel?: ChatModelRoute | null;
  /** The member's picture from the team file (AGT-5549); absent without one. */
  portraitUrl?: string | null;
}

/**
 * Answer of `POST /api/runner/{contextKey}/orchestrator-chat/recipient`
 * (AGT-5098): who would answer the draft and why. `recipient` is null for
 * the Studio chat. `candidates` are the members covering the context;
 * `unavailable` are the project's other members with the reason they
 * cannot answer here.
 */
export interface ChatRecipientResponse {
  recipient: ChatRecipientMember | null;
  /**
   * `handle`, `alias`, `conversation`, `coverage`, `multiple`, `studio`,
   * `chosen`, `retired`, `retired-successor`, `paused`, `inactive` or `out-of-scope`.
   */
  reason: string;
  candidates: ChatRecipientMember[];
  retired?: ChatRecipientMember | null;
  successor?: ChatRecipientMember | null;
  /** The member's current handle when the draft named a former one. */
  aliasOf?: string | null;
  /** Reason is `paused`, `retired`, `inactive`, `out-of-scope` or `not-covering`. */
  unavailable?: { member: ChatRecipientMember; reason: string }[] | null;
}

/** A question with 2 to 6 option buttons (CH-9, backend `ChatQuestion`). */
interface ChatQuestion {
  /** The model's question id; the answer names it. */
  id: string;
  question: string;
  options: { id: string; label: string; detail?: string | null; recommended: boolean }[];
  /** Offer a free-text Other answer next to the options. */
  allowOther: boolean;
}

/** The person's answer to a {@link ChatQuestion}: an option id or free text (backend `ChatQuestionAnswer`). */
export interface ChatQuestionAnswer {
  questionId: string;
  optionId?: string | null;
  text?: string | null;
}

export interface ChatDecision {
  id: string;
  mode: 'upward-only' | 'owner-only' | 'people-partner';
  leadHandle?: string | null;
  question?: string | null;
  choice?: string | null;
  options?: { id: string; label: string }[] | null;
}

/**
 * One typed action a reply proposed (CH-7, backend `ChatActionProposal`).
 * `requiresApproval` is false only for the Drafts, `card.create` into Backlog
 * and `document.create` (CH-8), which run on one click and offer Undo
 * (decision CH-D3 option A).
 */
export interface ChatActionProposal {
  id: string;
  contextKey: string;
  project: string;
  turnId: string;
  /** `person`: a control the person clicked, such as Publish on a Draft; it still waits for Approve. */
  origin: 'model' | 'directive' | 'person';
  /**
   * `card.create`, `card.move`, `card.continue`, `dossier.document`, `document.create`,
   * `document.publish` or `document.move`; a refused proposal may carry another kind.
   */
  kind: string;
  args: Record<string, unknown>;
  rationale: string;
  effect: string;
  requiresApproval: boolean;
  undoable: boolean;
  /** Lifecycle (`ChatActionStatuses`). */
  status: 'proposed' | 'approved' | 'rejected' | 'executed' | 'failed';
  createdAt: string;
  decidedAt?: string | null;
  decidedBy?: string | null;
  finishedAt?: string | null;
  resultKey?: string | null;
  /** Card storage id, or the document id for `document.*`. */
  resultId?: string | null;
  /** Repository path of the touched document's page (`docs/<id>/index.md`). */
  resultPath?: string | null;
  error?: string | null;
  undoneAt?: string | null;
  undoneBy?: string | null;
  decisionId?: string | null;
  impactPreview?: ChangePreviewRequest | null;
}

/** Answer of the chat action routes (CH-7). */
export interface ChatActionResponse {
  contextKey: string;
  proposal: ChatActionProposal | null;
  code?: string | null;
  error?: string | null;
}

/** Status of a streamed chat turn (CH-1, `OrchestratorChatTurnStatus`). */
export type OrchestratorChatTurnStatus = 'running' | 'completed' | 'stopped' | 'failed';

/** `202` answer of `POST /api/runner/{contextKey}/orchestrator-chat/turns`. */
export interface OrchestratorChatTurnAccepted {
  contextKey: string;
  turnId: string;
  status: OrchestratorChatTurnStatus;
}

/**
 * Server delivery state of a follow-up (TM-12): `queued` waits for the next
 * turn, `in-turn` was handed to the running turn's CLI session, and
 * `not-delivered` could not reach it. A delivered message leaves the list
 * and appears in the transcript.
 */
type OrchestratorChatFollowUpDelivery = 'queued' | 'in-turn' | 'not-delivered';

/**
 * One message queued while a turn of its context runs (CH-6). `request` is
 * the send body as the composer posted it.
 */
export interface OrchestratorChatFollowUp {
  id: string;
  queuedAt: string;
  request: { text: string };
  /** Absent in records written before steering; counts as `queued`. */
  delivery?: OrchestratorChatFollowUpDelivery | null;
  deliveryReason?: string | null;
}

/** Answer of `GET /api/runner/{contextKey}/orchestrator-chat/follow-ups`. */
export interface OrchestratorChatFollowUpList {
  contextKey: string;
  items: OrchestratorChatFollowUp[];
  /** The context's running turn, so a reloaded browser can follow it. */
  runningTurnId?: string | null;
  /** True while that turn runs in a CLI session that takes steered messages (TM-12). */
  steer?: boolean;
}

/** Answer of `POST .../follow-ups`; `startedTurnId` is set when no turn ran and the queue went out at once. */
export interface OrchestratorChatFollowUpQueued {
  contextKey: string;
  item: OrchestratorChatFollowUp;
  startedTurnId: string | null;
}

/** `202` answer of `POST .../follow-ups/{id}/send-now`. */
export interface OrchestratorChatSendNowAccepted {
  contextKey: string;
  turnId: string;
  status: OrchestratorChatTurnStatus;
  stoppedTurnId: string | null;
  sessionSend?: boolean;
}

/**
 * One streamed chat turn event (CH-1, `OrchestratorChatTurnEvent`). It reaches
 * the browser as the hub's `orchestratorChatTurnEvent` and through the replay
 * route; `seq` starts at 1 and grows by one per event of the turn.
 */
export interface OrchestratorChatTurnStreamEvent {
  type: 'step.started' | 'step.completed' | 'text.delta' | 'text.completed'
    | 'turn.finished' | 'turn.stopped' | 'turn.failed'
    /** The turn runs in a CLI session; `status` is `steer` or `queue` (TM-12). */
    | 'turn.session'
    /** A follow-up handed to the turn changed state; `stepId` is its id, `status` the state. */
    | 'follow-up.updated'
    /** AGT-5165: the turn stored an artifact version; the label reads "wrote <name>/v<N>". */
    | 'artifact.version' | 'steering.message'
    /** AGT-5103: a second-opinion exchange changed; `turnId` is its decision id and `seq` is 0. */
    | 'opinion.updated';
  contextKey: string;
  turnId: string;
  seq: number;
  at: string;
  label: string;
  stepId?: string | null;
  kind?: string | null;
  status?: string | null;
  text?: string | null;
  replyTurnId?: string | null;
  error?: string | null;
}

/** Answer of `GET .../orchestrator-chat/turns/{turnId}/events?after={seq}`. */
export interface OrchestratorChatTurnEventPage {
  contextKey: string;
  turnId: string;
  status: OrchestratorChatTurnStatus;
  lastSeq: number;
  droppedEvents: number;
  events: OrchestratorChatTurnStreamEvent[];
}

/** One CLI of the chat model allow-list (CH-10, backend `ChatModelAllowListEntry`). */
export interface ChatModelAllowListEntry {
  cliType: string;
  /** Model ids; an entry ending in `*` allows every id with that prefix. */
  models: string[];
  /** Allowed efforts; empty when the CLI takes no effort choice. */
  thinkingLevels: string[];
}

/** A chat CLI, model and effort (backend `ChatModelRoute`). */
export interface ChatModelRoute {
  cliType: string;
  model: string;
  thinkingLevel: string | null;
}

/** Answer of `GET /api/runner/orchestrator-chat/model-allow-list` (backend `ChatModelAllowList`). */
export interface ChatModelAllowList {
  entries: ChatModelAllowListEntry[];
  default: ChatModelRoute;
}

/**
 * Answer of `GET` and `POST /api/orchestrator/sessions/chat-model` (AGT-5166):
 * the model the person switched one conversation to, or null when the
 * conversation follows the member's chat model.
 */
export interface OrchestratorChatModelOverride {
  contextKey: string;
  override?: ChatModelRoute | null;
}

export interface StudioChatTurnMetadata {
  /** How the turn ended, for example `stopped`; absent on older turns. */
  status?: string | null;
  model?: string | null;
  effort?: string | null;
  providerThreadId?: string | null;
  host?: string | null;
  queuedAt?: string | null;
  startedAt?: string | null;
  finishedAt?: string | null;
  /** First output of any kind of the run (backend `ChatTurnMetadata.FirstEventAt`). */
  firstEventAt?: string | null;
  /** First visible answer text of the run (backend `ChatTurnMetadata.FirstTextAt`). */
  firstTextAt?: string | null;
  inputTokens?: number | null;
  cachedInputTokens?: number | null;
  outputTokens?: number | null;
  reasoningTokens?: number | null;
  cost?: number | null;
  currency?: string | null;
  priceCatalogueVersion?: string | null;
}

/** Context blocks the backend composed into one orchestrator reply request. */
export interface OrchestratorContextReceipt {
  scope: 'project' | 'task' | string;
  contextKey: string;
  taskKey?: string | null;
  includedBlocks: string[];
  capturedAt: string;
  receiptId?: string | null;
  userTurnId?: string | null;
  budget?: OrchestratorContextBudgetReceipt | null;
  sources?: OrchestratorContextSourceReceipt[] | null;
}

export interface OrchestratorContextBudgetReceipt {
  automaticSoftCapTokens: number;
  automaticHardCapTokens: number;
  totalHardCapTokens: number;
  estimatedIncludedTokens: number;
}

export interface OrchestratorContextSourceReceipt {
  sourceId: string;
  kind: string;
  revision?: string | null;
  sha256?: string | null;
  freshness: string;
  includedCharacters: number;
  estimatedTokens: number;
  status: 'included' | 'excerpted' | 'unresolved' | 'unavailable' | 'blocked' | 'oversize' | string;
  reason?: string | null;
}

export interface OrchestratorConversationScope {
  kind: 'project' | 'workbench' | 'task';
  contextKey: string;
  projectId: string;
  taskKey?: string | null;
  workbenchKey?: string | null;
}

export interface OrchestratorActiveSurface {
  kind: string;
  reference?: string | null;
  title?: string | null;
  revision?: string | null;
  taskKey?: string | null;
  selection?: string[] | null;
}

export interface OrchestratorContextReference {
  kind: 'task' | 'page' | 'repository-file' | 'commit' | 'chat-attachment';
  reference: string;
  projectId?: string | null;
  revision?: string | null;
}

export interface OrchestratorContextBudget {
  automaticSoftCapTokens: number;
  automaticHardCapTokens: number;
  totalHardCapTokens: number;
  charactersPerEstimatedToken: number;
}

/** Immutable context snapshot captured before a chat POST starts. */
export interface OrchestratorContextEnvelope {
  scope: OrchestratorConversationScope;
  activeSurface?: OrchestratorActiveSurface | null;
  explicitReferences: OrchestratorContextReference[];
  budget: OrchestratorContextBudget;
  capturedAt: string;
  /** AGT-5860: the part of the card the message is about; absent asks about the whole card. */
  focus?: CardFocus;
}

export interface OrchestratorChatAttachment {
  alt: string;
  relativePath: string;
  /**
   * Base64-encoded image bytes for the multimodal fast path. When set, the
   * backend hands the bytes straight to Claude as an image content block in
   * the same user message as the text - no Read tool call needed. Optional;
   * the field is dropped before the turn is persisted so the audit log
   * stays text-only.
   */
  inlineBase64?: string | null;
  /** MIME type of {@link inlineBase64}, e.g. `image/png`. */
  mimeType?: string | null;
}

export interface OrchestratorChatResponse {
  project: string;
  turns: OrchestratorChatTurn[];
  /** Second-opinion exchanges of the context (AGT-5103). */
  opinionGroups?: ChatOpinionGroup[] | null;
  executionContext?: ChatExecutionContext | null;
  executionReadiness?: ChatExecutionReadiness | null;
}

export interface ChatExecutionReadiness {
  ready: boolean;
  code: string;
  reason: string | null;
}

export interface ChatExecutionContext {
  executionKind: 'local' | 'remote';
  hostName: string;
  repoPath?: string | null;
  branch?: string | null;
  headSha?: string | null;
  state: 'ready' | 'resolving' | string;
  capturedAt: string;
}

/**
 * Navigation context the frontend sends with every project-chat POST so the
 * orchestrator can answer context-dependent questions ("what is the current
 * task?", "explain this") against the page the operator is actually on.
 *
 * Background: before this field existed the chat agent answered context
 * questions in vacuum and hallucinated freely (2026-05-09 "Conversation,
 * Foul Conversation" incident). Every field is optional; the backend treats
 * a missing `currentTaskId` as "no task in scope" and the agent must not
 * invent one.
 */
export interface ChatNavigationContext {
  currentPage?: string | null;
  currentTaskId?: string | null;
  currentTaskKey?: string | null;
  currentTaskTitle?: string | null;
  currentTaskState?: string | null;
  currentLaneFilter?: string | null;
  viewportTimestamp?: string | null;
  observedSurface?: string | null;
  affectedComponent?: string | null;
  pageRef?: string | null;
  pageTitle?: string | null;
  pageType?: string | null;
  pageExcerpt?: string | null;
}

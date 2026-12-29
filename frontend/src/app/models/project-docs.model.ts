export interface SecurityMeta {
  lastReviewDate: string | null;
  rating: string | null;
  summary: string | null;
}

export interface SecurityFileEntry {
  name: string;
  relPath: string;
  updatedAt: string;
  size: number;
}

export interface SecurityOverview {
  projectName: string;
  baseDir: string;
  exists: boolean;
  meta: SecurityMeta;
  files: SecurityFileEntry[];
}

export interface SecurityFileContent {
  relPath: string;
  content: string;
}

export interface WikiFileEntry {
  name: string;
  relPath: string;
  title: string;
  updatedAt: string;
  size: number;
}

export interface WikiOverview {
  projectName: string;
  baseDir: string;
  exists: boolean;
  files: WikiFileEntry[];
}

export interface WikiFileContent {
  relPath: string;
  content: string;
}

export interface WikiFileSaveResult {
  relPath: string;
  saved: boolean;
  changed: boolean;
  sha: string | null;
  branch: string | null;
}

/** Per-document provenance parsed from YAML frontmatter (mirrors backend WikiDocMetadata). */
export interface WikiDocMetadata {
  model: string | null;
  updatedAt: string | null;
  reason: string | null;
  taskKey: string | null;
  status: string | null;
  runCount: string | null;
  hasFrontmatter: boolean;
}

/** One git commit that touched a wiki doc (mirrors backend GitCommitInfo). */
export interface WikiCommitInfo {
  sha: string;
  shortSha: string;
  authorDateUtc: string;
  author: string;
  subject: string;
  filesChanged: number;
  added: number;
  removed: number;
}

/** Provenance + git history for a single wiki document. */
export interface WikiFileHistory {
  relPath: string;
  model: string | null;
  metadata: WikiDocMetadata;
  commits: WikiCommitInfo[];
  relatedTasks?: RelatedTaskReference[];
}

export interface RelatedTaskReference {
  key: string;
  title: string;
  linkedAt: string;
  source: 'auto' | 'manual';
  exists: boolean | null;
}

/** Kind of a wiki tree node: a folder, or a document by source type. */
export type WikiNodeType = 'folder' | 'md' | 'html' | 'json';

/** Curated consolidation status of a wiki page. */
export type WikiClassificationStatus = 'aktuell' | 'veraltet' | 'ueberholt' | 'archived';

/**
 * Curation classification of one wiki page (mirrors backend
 * `WikiClassification`): read from the companion sidecar's `classification`
 * block, with the backend filling the `type` from a per-folder default when a
 * page has no sidecar. Absent/null on folders and unclassified pages.
 */
export interface WikiClassification {
  status: WikiClassificationStatus | string | null;
  /** Docs-relative path of the successor page when status is `ueberholt`. */
  supersededBy: string | null;
  /** konzept | adr | contract | domain-map | analyse | runbook | workbench | mockup | proposal | generiert | index */
  type: string | null;
  /** Canonical interactive page kind derived by the backend. */
  pageType?: 'doc' | 'concept' | 'workbench' | 'incident' | 'report' | null;
  /** ISO date of the consolidation analysis. */
  analyzedAt: string | null;
}

/** One retained agent tool-use read in the adjacent companion. */
export interface WikiAgentReadRecent {
  at: string;
  taskKey: string;
}

/** Durable observed read count for one wiki page. Never a drift/gate signal. */
export interface WikiAgentReads {
  total: number;
  lastReadAt: string | null;
  recent: WikiAgentReadRecent[];
}

/** Compact per-document metadata shown in the tree (mirrors backend WikiTreeMetadata). */
export interface WikiTreeMetadata {
  documentMode: string | null;
  temporalState: string | null;
  implementationState: string | null;
  driftGrade: string | null;
  hasDrift: boolean | null;
  driftScore: number | null;
  quality: string | null;
  duplicateSuspected: boolean | null;
  duplicateGroupSize: number | null;
  reportPath: string | null;
  summary: string | null;
  companionPath: string | null;
  sourceChangedSinceReview: boolean | null;
  findingsCount: number | null;
  agentReads?: WikiAgentReads | null;
}

/**
 * One node in the physical wiki tree (mirrors backend WikiTreeNode). A `folder`
 * carries `children`; a document node (`md` / `html` / `json`) is a leaf whose
 * `relPath` is the docs-root-relative path. `title` is the display label (first
 * H1 or JSON title for docs, order-prefix-stripped name otherwise). `metadata`
 * is present only when an adjacent `<source-file>.meta.json` companion
 * describes the source document.
 */
export interface WikiTreeNode {
  name: string;
  title: string;
  relPath: string | null;
  type: WikiNodeType;
  children: WikiTreeNode[];
  metadata?: WikiTreeMetadata | null;
  /** Curated classification (pages only; null for folders and unclassified pages). */
  classification?: WikiClassification | null;
  tags?: string[] | null;
  taggingStatus?: 'tagged' | 'tags-proposed' | null;
  /** Kind, owner and contributors (pages only, AGT-4786). */
  stewardship?: WikiPageStewardship | null;
}

/** The document kinds the document board and the Wiki share (Owner decision E16); only a Dossier can be a `goal` (AGT-5554). */
export type WikiDocumentKind = 'plan' | 'decision' | 'research' | 'guide' | 'story' | 'goal';

/** Where a page's kind or owner comes from. */
export type WikiStewardshipSource = 'sidecar' | 'dossier' | 'folder-rule' | 'default';

/**
 * Kind, owner and contributors of one Wiki page (AGT-4786): the Dossier
 * descriptor first for an entry page, then the `.meta.json` sidecar, then the
 * folder rules of `docs/app/wiki-page-rules.json`.
 */
export interface WikiPageStewardship {
  kind: WikiDocumentKind | null;
  kindSource: WikiStewardshipSource | null;
  owner: string | null;
  ownerTitle?: string | null;
  ownerSource: WikiStewardshipSource | null;
  contributors: string[];
}

/** The physical docs/ folder tree backing the wiki navigation. */
export interface WikiTree {
  projectName: string;
  baseDir: string;
  exists: boolean;
  root: WikiTreeNode[];
  source?: WikiSourceInfo | null;
}

export interface WikiSourceInfo {
  mode: 'checkout' | 'branch';
  branch: string;
  commit: string | null;
  shortCommit: string | null;
  writable: boolean;
  error: string | null;
}

/** One recently-edited wiki page (page / git author / when), newest first. */
export interface WikiRecentEdit {
  relPath: string;
  title: string;
  author: string;
  authorDateUtc: string;
  sha: string;
  shortSha: string;
  subject: string;
}

/** Recent-edits payload backing the wiki dashboard landing surface. */
export interface WikiRecentEdits {
  projectName: string;
  baseDir: string;
  exists: boolean;
  edits: WikiRecentEdit[];
}

/** Content of a wiki doc at a past commit (the "view old revision" payload). */
export interface WikiRevisionContent {
  relPath: string;
  sha: string;
  content: string;
}

export type WorkbenchStatus = 'draft' | 'active' | 'decision-pending' | 'decided' | 'documented' | 'archived' | 'invalid';

/** The five board columns every document state belongs to (Owner decision E14). */
export type DocumentColumn = 'draft' | 'proposed' | 'in-delivery' | 'current' | 'archived';

/** One state of a document kind, served by the backend map with its labels. */
export interface DocumentStateOption {
  state: string;
  label: string;
  column: DocumentColumn;
  columnLabel: string;
}

export interface MoveDocumentStateRequest {
  state: string;
  reason: string;
  actor: string;
}

export interface DocumentStateResult {
  success: boolean;
  errorCode: string | null;
  error: string | null;
  workbenchId: string;
  kind: string | null;
  state: string | null;
  status: string | null;
  owner: string | null;
  contributors: string[];
  revision: string | null;
  idempotent: boolean;
}
export type WorkbenchDecisionStage = 'prepared' | 'pending' | 'failed' | 'succeeded' | 'archived';
export type ArticlePattern = 'ui' | 'concept';
export type WorkbenchReviewVerdict = 'current' | 'partially-superseded' | 'superseded' | 'historical';

export interface WorkbenchReview {
  verdict: WorkbenchReviewVerdict;
  supersededBy: string[];
  reviewedAt: string;
  reviewedBy: string;
  note: string;
}

export interface WorkbenchTaskDraft {
  title: string;
  goal: string;
  acceptanceCriteria: string[];
  evidenceLinks: string[];
  chosenOption: string | null;
  relatedTaskKeys: string[];
  targetProject: string | null;
  initialLane: '1-preparation' | '2-ready';
  mode: 'coding';
  taskType: 'feature';
}

export type WorkbenchDecisionKind = 'single' | 'multi' | 'confirm';

/** One author-defined option discovered in the Dossier HTML. */
export interface WorkbenchDecisionOption {
  id: string;
  label: string;
}

/** Read-only definition discovered from the progressive-enhancement markup. */
export interface WorkbenchDecisionPoint {
  id: string;
  kind: WorkbenchDecisionKind;
  label: string;
  options: WorkbenchDecisionOption[];
  commentLabel: string | null;
}

/** Operator input persisted in the descriptor's decision receipt. */
export interface WorkbenchDecisionResponse {
  decisionId: string;
  kind: WorkbenchDecisionKind;
  selectedOptionIds: string[];
  /** The whole comment; the server only ever extends the comment of a recorded answer. */
  comment: string | null;
  /** AGT-5592: `comment` is the answer in the person's own words; no option counts as chosen. */
  ownAnswer?: boolean;
  /** The parts of the comment with name and time; written by the server, ignored in a request. */
  commentEntries?: WorkbenchDecisionComment[];
  /** ISO UTC time of the last change of the chosen options; written by the server, ignored in a request. */
  answeredAt?: string | null;
}

export interface WorkbenchDecisionComment {
  text: string;
  by: string;
  /** ISO UTC timestamp; empty when an older receipt does not name it. */
  at: string;
}

/** The durable decision receipt stored inside `workbench.json` (schema v2). */
export interface WorkbenchDecisionProjection {
  outcome: 'feature-spawn' | 'rework' | 'archive';
  action?: 'created-card' | 'rework-requested' | 'archived' | null;
  state: 'pending' | 'failed' | 'succeeded';
  operationId: string;
  sourceRevision: string | null;
  sourceFingerprint: string | null;
  preparedAt: string;
  preparedBy: string;
  confirmedAt: string | null;
  confirmedBy: string | null;
  decidedAt: string | null;
  reason: string | null;
  failure: string | null;
  spawnedTaskKeys: string[];
  responses: WorkbenchDecisionResponse[];
  taskDraft: WorkbenchTaskDraft | null;
  cliType?: string | null;
  model?: string | null;
  thinkingLevel?: string | null;
  sourceEntryFingerprint?: string | null;
  /** The owner's free-text rework request (AGT-3703). */
  request?: string | null;
  /** The card a rework request asked to run the revision. */
  revisionTaskKey?: string | null;
  /**
   * The revision card's route before a rework round that changed it; the
   * receipt's own cliType/model/thinkingLevel is the confirmed route (AGT-3838).
   */
  routeChangedFrom?: WorkbenchAgentRoute | null;
}

/** A card's CLI, model and thinking level; a missing part means the CLI default. */
export interface WorkbenchAgentRoute {
  cliType?: string | null;
  model?: string | null;
  thinkingLevel?: string | null;
}

/**
 * The card a rework request runs its revision on (AGT-3703). `available` is
 * false when no source concept card can take a follow-up round; `reason`
 * then says why.
 */
export interface WorkbenchRevisionCard {
  available: boolean;
  key: string | null;
  jobId: string | null;
  title: string | null;
  lane: string | null;
  mode: string | null;
  reason: string | null;
  /** The card's current route; the rework form preselects it (AGT-3838). */
  cliType?: string | null;
  model?: string | null;
  thinkingLevel?: string | null;
}

/** What happened to the follow-up round a confirmed rework request asked for. */
export interface WorkbenchRevisionRound {
  status: 'started' | 'queued' | 'saved' | 'failed' | 'updated' | 'unchanged';
  taskKey: string;
  title: string | null;
  queueReason: string | null;
  detail: string | null;
  queuePosition?: number | null;
}

/** A card an option starts; title and lane are absent when the project has no such card. */
export interface DocumentOptionCard {
  key: string;
  title?: string | null;
  lane?: string | null;
}

/** How far the cards of a confirmed answer are (AGT-5557). */
export type DecisionProgressStep = 'decided' | 'in-work' | 'checked' | 'live';

export interface DecisionProgressCard extends DocumentOptionCard {
  /** The card runs in production; null without a production environment, for a card that has not started and while the state is unknown. */
  live: boolean | null;
}

/** Computed by the server when the document is read; never stored. */
export interface DecisionProgress {
  step: DecisionProgressStep;
  /** The cards of the chosen option; empty when it names none. */
  cards: DecisionProgressCard[];
  /** The first card that cannot go on without a person, with one sentence. */
  heldBy: { key: string; title?: string | null; reason: 'escalated' | 'waits-for-person' | 'brief-refused'; sentence: string } | null;
  /** The responsible member of the document's goal, for an answer without cards. */
  plannedBy?: string | null;
}

/** What one confirmed answer did to one card (AGT-5556). */
export interface DecisionCardStart extends DocumentOptionCard {
  status: 'started' | 'already-ready' | 'already-running' | 'already-finished' | 'refused' | 'returned';
  reason?: string | null;
}

export interface DecisionCardStarts {
  /** False when the person may not move cards in the project; the answers are saved in every case. */
  movesAllowed: boolean;
  message: string | null;
  answers: { decisionId: string; title: string; optionIds: string[]; cards: DecisionCardStart[] }[];
}

export interface WorkbenchDecisionResult {
  success: boolean;
  errorCode: string | null;
  error: string | null;
  workbenchId: string;
  operationId: string;
  outcome: 'feature-spawn' | 'rework' | 'archive' | 'record-only' | null;
  decisionStage: WorkbenchDecisionStage | null;
  revision: string | null;
  fingerprint: string | null;
  spawnedTaskKeys: string[];
  responses: WorkbenchDecisionResponse[];
  idempotent: boolean;
  /** Spawned cards the server removed because the decision was not recorded. */
  removedTaskIds?: string[];
  /** Spawned cards that stay on the board without a Dossier link. */
  retainedTaskIds?: string[];
  /**
   * The server-validated task draft for a feature decision. The backend never
   * creates the card itself: the client owns task creation through the existing
   * task API and may report the resulting keys back via `spawnedTaskKeys`.
   */
  taskDraft?: WorkbenchTaskDraft | null;
  revisionCard?: WorkbenchRevisionCard | null;
  revisionRound?: WorkbenchRevisionRound | null;
  /** The cards of saved answers; null for every other outcome. */
  cardStarts?: DecisionCardStarts | null;
}

export interface PrepareWorkbenchDecisionRequest {
  operationId: string;
  outcome: 'feature-spawn' | 'rework' | 'archive' | 'record-only';
  expectedRevision: string | null;
  expectedFingerprint: string | null;
  actor: string;
  archiveReason: string | null;
  task: WorkbenchTaskDraft | null;
  responses: WorkbenchDecisionResponse[];
  /** The owner's free-text rework request (AGT-3703). */
  request?: string | null;
}

/**
 * Confirm carries the same decision payload as prepare: prepare only validates
 * and fingerprints (it writes nothing), so confirm is the single durable write.
 */
export interface ConfirmWorkbenchDecisionRequest {
  operationId: string;
  outcome: 'feature-spawn' | 'rework' | 'archive' | 'record-only';
  expectedRevision: string | null;
  expectedFingerprint: string | null;
  actor: string;
  archiveReason: string | null;
  task: WorkbenchTaskDraft | null;
  responses: WorkbenchDecisionResponse[];
  /** Keys of cards the client already created for this decision, if any. */
  spawnedTaskKeys?: string[];
  /** Job ids of those cards; the server removes them when the decision is not recorded. */
  spawnedTaskIds?: string[];
  cliType?: string | null;
  model?: string | null;
  thinkingLevel?: string | null;
  request?: string | null;
  /** The follow-up prompt the source concept card receives for a rework request. */
  revisionPrompt?: string | null;
  confirmed: true;
}

export interface DocumentDecisionEntry {
  id: string;
  decisionId?: string | null;
  title: string;
  question?: string | null;
  options: Record<string, string>;
  /** Option id to the cards this option starts; absent when no option names a card. */
  optionCards?: Record<string, DocumentOptionCard[]> | null;
  /** Only in the document detail and only for a confirmed decision. */
  progress?: DecisionProgress | null;
  optionNotes?: string | null;
  recommended?: string | null;
  recommendation?: string | null;
  rationale?: string | null;
  status: 'open' | 'assumed' | 'decided' | 'superseded';
  assumedOption?: string | null;
  selectedOption?: string | null;
  confirmedBy?: string | null;
  supersedes?: string | null;
  supersededBy?: string | null;
  resolution?: string | null;
  history?: {
    state: string;
    editedBy?: string;
    editedAt?: string;
    note?: string;
    card?: string;
    cards?: string[];
    changes?: Record<string, unknown>;
  }[] | null;
}

export interface DocumentDecisionChange {
  action: 'confirm-assumed' | 'decide' | 'edit' | 'reopen' | 'supersede';
  decisionId?: string;
  decisionIds?: string[];
  option?: string;
  reason?: string;
  title?: string;
  question?: string;
  options?: Record<string, string>;
  rationale?: string;
  replacementId?: string;
}

export interface WorkbenchListItem {
  id: string;
  /** Stable project-scoped reference key. Null for legacy entries or a read-only source awaiting checkout backfill. */
  key?: string | null;
  title: string;
  summary: string;
  status: WorkbenchStatus;
  /** How the entrypoint renders: an HTML page in the sandboxed frame, or Markdown through the wiki renderer. */
  entryFormat?: 'html' | 'markdown';
  phase: 'shaping' | 'testing' | 'decision-ready' | null;
  updatedAtUtc: string;
  createdAtUtc?: string | null;
  entryPath: string;
  valid: boolean;
  error: string | null;
  sourceTaskKeys: string[];
  /** Primary task.dossier membership projected by the catalogue. */
  linkedTaskKeys?: string[];
  tags?: string[];
  /** Auto-tag outcome; proposals are retained without applying suggested tags. */
  taggingStatus?: 'tagged' | 'tags-proposed' | null;
  /** Presentation variant. Missing or unknown server values render as concept. */
  pattern?: ArticlePattern | null;
  /** Legacy descriptor bridge. Derived card references use the keyed endpoint. */
  relatedTaskKeys?: string[];
  /** Shared lifecycle projection. Present on schema-v2 descriptors. */
  lifecycleState?: WikiLifecycleState | null;
  editedBy?: string | null;
  lifecycleHistory?: WikiLifecycleHistoryEntry[] | null;
  decision?: WorkbenchDecisionProjection | null;
  decisionStage?: WorkbenchDecisionStage | null;
  /** Dossier-level gate count until inline decision points extend it. */
  openDecisionCount?: number;
  assumedDecisionCount?: number;
  decisionEntries?: DocumentDecisionEntry[] | null;
  decisionRevision?: string | null;
  /** Operator choices recorded before concept acceptance. */
  recordedResponses?: WorkbenchDecisionResponse[];
  /** The responsible member of the goal, for the answers to questions that stand only in the page (AGT-5557). */
  plannedBy?: string | null;
  documentation?: WorkbenchDocumentationProjection | null;
  /** Missing means this Dossier has never received a relevance review. */
  review?: WorkbenchReview | null;
  /** Server-derived from the configured age threshold and related-card completion. */
  reviewDue?: boolean;
  /** Document kind (plan, decision, research, guide, story, backend/Policies/dossier-kinds.v1.json) and its label; null when unset. */
  kind?: string | null;
  kindLabel?: string | null;
  /** The stored state in the kind's vocabulary, its product label, and its board column. */
  state?: string | null;
  stateLabel?: string | null;
  column?: DocumentColumn | null;
  columnLabel?: string | null;
  /** What cards, decisions and review suggest; a hint, never written. */
  derivedState?: string | null;
  derivedStateLabel?: string | null;
  derivedColumn?: DocumentColumn | null;
  derivedReason?: string | null;
  /** True when stored and derived state differ: the Studio shows `check`. */
  stateCheck?: boolean;
  /** Owner teamMember id and title, and the contributor teamMembers. */
  owner?: string | null;
  ownerTitle?: string | null;
  contributors?: string[];
  contributorTitles?: string[];
  /** Keys of the project goals this Dossier contributes to (AGT-4768). */
  goals?: string[];
}

export interface RecordWorkbenchReviewRequest {
  verdict: WorkbenchReviewVerdict;
  supersededBy: string[];
  reviewedBy: 'Operator' | string;
  note: string;
}

export interface WorkbenchReviewResult {
  success: boolean;
  errorCode: string | null;
  error: string | null;
  workbenchId: string;
  review: WorkbenchReview | null;
  revision: string | null;
}

export interface WorkbenchDocumentationReference {
  key: string;
  exists: boolean;
  terminal: boolean;
  lane: string | null;
}

export interface WorkbenchDocumentationProjection {
  eligible: boolean;
  totalCount: number;
  terminalCount: number;
  openCount: number;
  missingCount: number;
  references: WorkbenchDocumentationReference[];
  /** Server-written reason naming the open or missing cards; null once the item can be documented. */
  blockedReason?: string | null;
}

export interface DocumentWorkbenchResult {
  success: boolean;
  errorCode: string | null;
  error: string | null;
  workbenchId: string;
  status: 'documented' | '';
  revision: string | null;
  fingerprint: string | null;
  idempotent: boolean;
}

export interface WorkbenchCatalogue {
  projectName: string;
  includesHistory: boolean;
  count: number;
  items: WorkbenchListItem[];
}

export interface WorkbenchOverviewItem {
  projectName: string;
  workbench: WorkbenchListItem;
}

/** One document of `GET /api/workbenches?view=brief`, the small list of the phone view (AGT-5396). */
export interface WorkbenchBriefDocument {
  id: string;
  key: string | null;
  title: string;
  kind: string | null;
  updatedAt: string;
  /** One plain sentence of the summary, at most 160 characters. */
  sentence: string;
  /** Reading time in minutes. */
  minutes: number;
  /** Open questions that still wait for an answer. */
  questions: number;
  /** False for history. */
  current: boolean;
}

export interface WorkbenchBriefOverview {
  count: number;
  projects: { id: string; name: string; documents: WorkbenchBriefDocument[] }[];
}

export interface DocumentKindDefinition {
  id: string;
  label: string;
  states: DocumentStateOption[];
}

export interface WorkbenchOverview {
  projectName: string | null;
  count: number;
  currentCount: number;
  historyCount: number;
  items: WorkbenchOverviewItem[];
  columns?: { id: DocumentColumn; label: string }[];
  kinds?: DocumentKindDefinition[];
  unsetKindStates?: DocumentStateOption[];
}

export type WorkbenchHubEventType =
  | 'created'
  | 'updated'
  | 'decisionRecorded'
  | 'reviewRecorded'
  | 'statusChanged'
  | 'reconnected';

export interface WorkbenchHubEvent {
  type: WorkbenchHubEventType;
  projectName: string | null;
  workbenchId: string | null;
  workbench: WorkbenchListItem | null;
  previousStatus: WorkbenchStatus | null;
  occurredAtUtc: string;
}

export interface WorkbenchDocument {
  workbench: WorkbenchListItem;
  html: string;
  branch: string | null;
  revision: string | null;
  workingTreeModified: boolean;
  fingerprint: string | null;
  entryFingerprint?: string | null;
  cards?: DossierCardList | null;
  revisionCard?: WorkbenchRevisionCard | null;
  revisionRound?: WorkbenchRevisionRound | null;
  /** Whether Create implementation cards can work for this Dossier (AGT-3875). */
  promotion?: WorkbenchPromotion | null;
  /** The states the document's kind allows, for the state menu. */
  states?: DocumentStateOption[] | null;
}

/** One HTML file below a Dossier folder (AGT-5027). `path` is folder-relative. */
export interface WorkbenchPreviewFile {
  path: string;
  repoPath: string;
  bytes: number;
}

/** `GET /api/projects/{projectName}/workbenches/{id}/previews`. */
export interface WorkbenchPreviewList {
  workbenchId: string;
  folder: string;
  items: WorkbenchPreviewFile[];
}

/** Why a Dossier cannot promote implementation cards; null reason when it can. */
export type WorkbenchPromotionReason =
  | 'no-concept-card' | 'no-review' | 'review-failed' | 'no-proposals'
  | 'other-dossier' | 'repository-unavailable';

export interface WorkbenchPromotion {
  available: boolean;
  reason: WorkbenchPromotionReason | null;
  message: string | null;
  sourceTaskKey: string | null;
  sourceJobId: string | null;
  sourceTitle: string | null;
  sourceLane: string | null;
  proposalCount: number;
}

export interface DossierCardList {
  projectName: string;
  dossierKey: string | null;
  dossierPath: string;
  implementationSlices: number;
  completedSlices: number;
  cards: {
    key: string; id: string; title: string; lane: string; state: string;
    environments: string[]; section: string | null; decision: string | null;
    implementationIndex: number | null;
  }[];
}

export interface WorkbenchTaskReferences {
  projectName: string;
  workbenchKey: string;
  workbenchId: string;
  legacyTaskKeys: string[];
  items: {
    sourceKey: string | null;
    sourceJobId: string;
    sourceTitle: string;
    sourceState: string;
    sourceWatchPath: string;
    kind: 'workbenches';
  }[];
}

// ---- Wiki Pulse (PULSE-1: the generated wiki landing view) ----

/** One change-feed row: a recently-edited page + top-folder badge + task key. */
export interface WikiPulseFeedItem {
  relPath: string;
  title: string;
  author: string;
  authorDateUtc: string;
  sha: string;
  shortSha: string;
  subject: string;
  areaSlug: string | null;
  areaTitle: string | null;
  taskKey: string | null;
}

/** Change-feed section (recently-edited pages, newest first). */
export interface WikiPulseFeed {
  available: boolean;
  reason: string | null;
  items: WikiPulseFeedItem[];
}

/** One unfiled page plus the reason it landed in the inbox. */
export interface WikiPulseInboxItem {
  relPath: string;
  title: string;
  type: WikiNodeType;
  reason: string;
}

/** Inbox section (loose / unfiled pages; an empty list is healthy). */
export interface WikiPulseInbox {
  available: boolean;
  reason: string | null;
  count: number;
  items: WikiPulseInboxItem[];
}

/** One top-level docs folder's drift grade (worst page band + code-commit counts). */
export interface WikiPulseDriftArea {
  slug: string;
  title: string;
  grade: string; // Fresh | Aging | Stale | Empty
  pageCount: number;
  gradedPageCount: number;
  worstCommitCount: number;
  freshCount: number;
  agingCount: number;
  staleCount: number;
}

/** Roll-up of how many graded pages fall in each drift band. */
export interface WikiPulseDriftCounts {
  fresh: number;
  aging: number;
  stale: number;
  graded: number;
}

/** Drift-grading section (the per-top-folder grade bar + roll-up counts). */
export interface WikiPulseDrift {
  available: boolean;
  reason: string | null;
  overallGrade: string; // Fresh | Aging | Stale | Empty
  areas: WikiPulseDriftArea[];
  counts: WikiPulseDriftCounts;
}

/** One badly-graded page in the Pulse critical section (worst first). */
export interface WikiPulseCriticalItem {
  relPath: string;
  title: string;
  grade: string; // C | D
  assessment: string | null;
  gradedAt: string | null;
  model: string | null;
  reportPath: string | null;
  areaTitle: string | null;
}

/**
 * Critical-pages section (AGT-2051): pages a wiki-grading run scored C or D,
 * worst first, from the companion grading blocks. The LLM grade supplements the
 * deterministic drift bar. Always available (filesystem read); `overallGrade` is
 * the worst listed grade or `none`.
 */
export interface WikiPulseCritical {
  available: boolean;
  reason: string | null;
  count: number;
  overallGrade: string; // D | C | none
  items: WikiPulseCriticalItem[];
}

export interface WikiPulseWarningItem {
  kind: 'human-action' | 'dead-link';
  title: string;
  detail: string;
  humanAction: string;
  relPath: string | null;
  status: string | null;
}

export interface WikiPulseWarnings {
  available: boolean;
  reason: string | null;
  count: number;
  items: WikiPulseWarningItem[];
}

export interface WikiPulseLiveRun {
  taskKey: string;
  lane: string;
  startedAtUtc: string;
  docsFilesChanged: number;
}

export interface WikiPulseActivity {
  available: boolean;
  reason: string | null;
  runs: WikiPulseLiveRun[];
}

export type WikiLifecyclePageKind = 'design' | 'concept' | 'exploration' | 'workbench';
export type WikiLifecycleState = 'in-progress' | 'review-requested' | 'decided' | 'documented' | 'done';

export interface WikiLifecycleHistoryEntry {
  state: WikiLifecycleState | string;
  editedBy: string | null;
  editedAtUtc: string;
  note: string | null;
}

export interface WikiLifecycleItem {
  relPath: string;
  title: string;
  pageKind: WikiLifecyclePageKind | string;
  state: WikiLifecycleState | string;
  editedBy: string | null;
  editedAtUtc: string | null;
  history: WikiLifecycleHistoryEntry[];
  workbenchId: string | null;
  valid: boolean;
  error: string | null;
}

export interface WikiPulseLifecycle {
  available: boolean;
  reason: string | null;
  count: number;
  items: WikiLifecycleItem[];
}

/**
 * The generated wiki Pulse landing view: a read-only composition of the change
 * feed, the sort-needed inbox, the deterministic drift grade bar, and the LLM
 * critical-pages section. Not a wiki page - it is generated, never editable.
 * Each section carries its own `available` + `reason` so a missing source
 * degrades to an empty state.
 */
export interface WikiPulse {
  projectName: string;
  baseDir: string;
  exists: boolean;
  generatedAtUtc: string;
  feed: WikiPulseFeed;
  inbox: WikiPulseInbox;
  drift: WikiPulseDrift;
  critical: WikiPulseCritical;
  warnings?: WikiPulseWarnings;
  activity?: WikiPulseActivity;
  lifecycle?: WikiPulseLifecycle;
  workbenches?: WorkbenchCatalogue | null;
}

// ---- Wiki folder overview / search / curated home (agreed backend contracts) ----

/** Kind of a folder-overview child: a subfolder or a document page. */
export type WikiFolderChildKind = 'folder' | 'page';

/**
 * One row of a folder overview (mirrors the agreed
 * `GET /api/projects/{p}/wiki/folder/{relPath}` contract). Folders carry
 * `childCount` (and a null `fileType`); pages carry `fileType` + `size`.
 */
export interface WikiFolderChild {
  name: string;
  relPath: string;
  kind: WikiFolderChildKind;
  fileType: 'md' | 'html' | null;
  title: string;
  summary: string | null;
  updatedAt: string | null;
  /** Git author date when available; mtime is the marked fallback for pages without history. */
  updatedAtSource?: 'git' | 'mtime' | null;
  size: number | null;
  childCount: number | null;
  /** Curated classification (pages only; null for folders and unclassified pages). */
  classification?: WikiClassification | null;
  /** Observed agent reads (pages only). */
  agentReads?: WikiAgentReads | null;
  /** Kind, owner and contributors (pages only, AGT-4786). */
  stewardship?: WikiPageStewardship | null;
}

/** Overview of one wiki folder: its path, display name, and direct children. */
export interface WikiFolderOverview {
  path: string;
  name: string;
  children: WikiFolderChild[];
}

/**
 * One search hit. `snippet` may carry `<em>` highlight markup only; everything
 * else arrives escaped and is additionally sanitised client-side before render
 * (see `sanitizeWikiSearchSnippet`).
 */
export interface WikiSearchResult {
  relPath: string;
  title: string;
  kind: string;
  snippet: string;
  score: number;
  updatedAt: string | null;
}

/** Response of `GET /api/projects/{p}/wiki/search?q=&semantic=&limit=`. */
export interface WikiSearchResponse {
  query: string;
  semanticUsed: boolean;
  expandedTerms: string[];
  durationMs: number;
  results: WikiSearchResult[];
}

/** One curated entry link; `exists=false` marks a dangling curated target. */
export interface WikiHomeLink {
  relPath: string;
  label: string;
  note: string | null;
  exists: boolean;
}

/** One curated section ("Einstiege") of the wiki home surface. */
export interface WikiHomeSection {
  title: string;
  links: WikiHomeLink[];
}

/** Response of `GET /api/projects/{p}/wiki/home` (curated landing links). */
export interface WikiHome {
  sections: WikiHomeSection[];
}

// ---- Wiki grading maintenance run (AGT-2051) ----

/** Lifecycle of a grading run (mirrors backend WikiGradingRunState, camelCased). */
export type WikiGradingRunState = 'running' | 'completed' | 'aborted' | 'failed';

/** One row in the run's recent-outcome tail. */
export interface WikiGradingRunItem {
  relPath: string;
  grade: string;
  outcome: string; // Graded | Skipped | Failed
}

/** Live status of a grading run, polled by the trigger UI. */
export interface WikiGradingRunStatus {
  projectName: string;
  runId: string;
  state: WikiGradingRunState;
  cliType: string;
  model: string;
  thinkingLevel: string | null;
  force: boolean;
  total: number;
  processed: number;
  graded: number;
  skipped: number;
  failed: number;
  critical: number;
  currentRelPath: string | null;
  startedAtUtc: string;
  completedAtUtc: string | null;
  error: string | null;
  recent: WikiGradingRunItem[];
}

/** Envelope for the status poll: `status` is null until the first run starts. */
export interface WikiGradingStatusResponse {
  status: WikiGradingRunStatus | null;
}

/** Result of an abort request. */
export interface WikiGradingAbortResponse {
  aborted: boolean;
  status: WikiGradingRunStatus | null;
}

/** Body for starting a run; every field falls back to the maintenance default. */
export interface WikiGradingRunBody {
  cliType?: string;
  model?: string;
  thinkingLevel?: string | null;
  force?: boolean;
  limit?: number;
}

/** The workspace maintenance-model default (its own CLI-management config class). */
export interface WikiMaintenanceModelConfig {
  cliType: string;
  model: string;
  thinkingLevel: string | null;
}

export interface ArchitectureDecisionSummary {
  id: string;
  title: string;
  date: string | null;
  status: string;
  body: string;
}

export interface ArchitectureOverview {
  projectName: string;
  sourceFile: string;
  exists: boolean;
  preamble: string;
  decisions: ArchitectureDecisionSummary[];
}

/** A rule-file problem the backend skipped; mirrors `PromptRuleWarning`. */
export interface PromptRuleWarning {
  code: string;
  sourcePath: string;
  message: string;
}

/**
 * The effective card-writing guide of a project (AGT-4726): the platform
 * default plus the optional project addition, as authoring runs receive it.
 * Mirrors backend `CardWritingGuideResponse`.
 */
export interface CardWritingGuide {
  id: string;
  heading: string;
  version: string;
  hash: string;
  markdown: string;
  checklistMarkdown: string;
  platformVersion: string;
  projectVersion: string | null;
  projectSourcePath: string | null;
  warnings: PromptRuleWarning[];
}

export interface ProjectStyleGuideAppliesTo {
  projects: string[];
  technologies: string[];
  taskAreas: string[];
}

export interface ProjectTechnology {
  key: string;
  displayLabel: string;
}

export interface ProjectStyleGuideMatch {
  projectWildcard: boolean;
  projectSelector: string;
  technologyWildcard: boolean;
  technologies: ProjectTechnology[];
}

export interface ProjectStyleGuide {
  id: string;
  title: string;
  relPath: string;
  summary: string;
  promptSummary: string;
  version: string;
  appliesTo: ProjectStyleGuideAppliesTo;
  match: ProjectStyleGuideMatch;
}

export interface ProjectStyleGuideCatalogue {
  projectKey: string;
  projectDisplayName: string;
  technologies: ProjectTechnology[];
  guides: ProjectStyleGuide[];
  warnings: { relPath: string; message: string }[];
  snapshotId: string;
  capturedAtUtc: string;
  refreshAfterUtc: string;
}

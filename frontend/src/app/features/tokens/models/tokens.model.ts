/**
 * Cycle 9 tokens feature models. Lifted out of `models/job.model.ts`
 * per ADR-0034. Re-exported from the legacy file so existing imports
 * keep working; new code should import from this feature folder.
 *
 * Covers per-job token summaries, per-project + workspace rollups,
 * timeline buckets, and ad-hoc Haiku CLI usage. Token-cost lives
 * here too because it's always paired with the rollups it explains.
 */

export interface TaskTokenCall {
  ts: string;
  /** Canonical catalog model id, or a raw unrecognized id. Prefer `displayModel` for UI. */
  model: string | null;
  /** Human-readable model label; falls back to `model` for ids absent from the registry. */
  displayModel?: string | null;
  participantId?: string | null;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  estimatedApiCostUsd?: number;
  modelPriced?: boolean;
  /** Model requested by the card for this run. */
  pinnedModel?: string | null;
  /** Provider usage reported a different model than the pin. */
  modelMismatch?: boolean;
  /**
   * Set only on an explicit zero-token marker for a remote run that ended
   * without priceable usage, e.g. `no-usage-reported` (AGT-4660).
   */
  unpricedReason?: string | null;
}

export interface TaskTokenSummary {
  calls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  totalTokens: number;
  estimatedApiCostUsd?: number;
  allModelsPriced?: boolean;
  lastModel: string | null;
  lastUpdate: string | null;
  entries: TaskTokenCall[];
  hasModelMismatch?: boolean;
}

export interface TokenSummaryByModel {
  model: string;
  modelId: string;
  cli: string | null;
  calls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  estimatedApiCostUsd: number;
  modelPriced: boolean;
  /** False only when the model id is absent from the pinned price catalog. */
  modelInCatalog?: boolean;
}

export interface TokenSummaryByProject {
  project: string;
  orchestratorLlmCalls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  estimatedApiCostUsd: number;
}

export interface TokenSummary {
  project: string;
  orchestratorEntries: number;
  orchestratorLlmCalls: number;
  totalInputTokens: number;
  totalOutputTokens: number;
  totalCacheReadTokens: number;
  totalCacheCreationTokens: number;
  estimatedApiCostUsd: number;
  allModelsPriced: boolean;
  /** Distinct actively used model ids absent from the pinned price catalog. */
  unknownModelCount?: number;
  byModel: TokenSummaryByModel[];
  disclaimer: string;
}

/**
 * Workspace-wide rollup of orchestrator tokens + theoretical API cost.
 * Mirrors backend `TokenSummaryAggregate`. Used by the status-bar usage
 * modal to render a single "tokens consumed" number on hover, without
 * forcing the user to pick a project first.
 */
export interface TokenSummaryAggregate {
  projects: number;
  orchestratorEntries: number;
  orchestratorLlmCalls: number;
  totalInputTokens: number;
  totalOutputTokens: number;
  totalCacheReadTokens: number;
  totalCacheCreationTokens: number;
  estimatedApiCostUsd: number;
  allModelsPriced: boolean;
  byModel: TokenSummaryByModel[];
  byProject: TokenSummaryByProject[];
  fetchedAt: string;
  firstActivity?: string;
  lastActivity?: string;
  disclaimer: string;
}

/**
 * Workspace-wide rollup of ad-hoc Claude Haiku CLI calls (title-generate,
 * status.md summary, prompt enhance, commit-message, supervisor soft
 * reasoning, etc.). These calls live outside the per-project orchestrator
 * log; the status-bar usage modal renders this aggregate in its own
 * section so the user can see the ambient Haiku spend the orchestrator
 * incurs on top of the main pipeline. Mirrors backend
 * `AdHocUsageAggregate`.
 */
export interface AdHocUsageAggregate {
  calls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  estimatedApiCostUsd: number;
  allModelsPriced: boolean;
  bySource: AdHocUsageBySource[];
  byDay: AdHocUsageByDay[];
  byModel: AdHocUsageByModel[];
  logPath: string;
  logSizeBytes: number;
  logModifiedAt: string | null;
  disclaimer: string;
}

export interface AdHocUsageBySource {
  source: string;
  calls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  estimatedApiCostUsd: number;
}

export interface AdHocUsageByDay {
  date: string;
  calls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  estimatedApiCostUsd: number;
}

export interface AdHocUsageByModel {
  model: string;
  modelId: string;
  cli: string | null;
  calls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  estimatedApiCostUsd: number;
  modelPriced: boolean;
}

/**
 * Workspace token-usage timeline. Mirrors backend `TokenTimeline`.
 * Powers the workspace token view at `#/workspace/tokens`. Each cell is
 * a (project, time-bucket) datum that the chart stacks on the y axis.
 */
export interface TokenTimeline {
  windowStart: string;
  windowEnd: string;
  windowHours: number;
  bucketMinutes: number;
  bucketCount: number;
  cells: TokenTimelineCell[];
  projects: TokenTimelineProject[];
  betterCandidateUsage?: BetterCandidateUsageLine[];
  /**
   * Per (project, model id, executing host) rows over the window (AGT-2986).
   * `model` is the stored id; `modelLabel` is resolved from the registry for
   * this response and equals the id when the registry does not know it.
   */
  models?: TokenTimelineModelUsage[];
  oneShotSources?: { source: string; calls: number; tokens: number; costUsd: number }[];
  /** Read health of the merged usage ledger (bus history plus task receipts). */
  freshness?: TokenTimelineFreshness;
  fetchedAt: string;
  disclaimer: string;
}

export interface TokenTimelineModelUsage {
  project: string;
  model: string;
  modelLabel: string;
  /** Remote runner id, `local`, or `remote-unrecorded` for pre-attribution receipts. */
  host: string;
  cliTypes: string[];
  calls: number;
  input: number;
  output: number;
  cacheRead: number;
  cacheWrite: number;
  total: number;
  dollars: number | null;
  allModelsPriced: boolean;
}

export interface TokenTimelineHostShare {
  host: string;
  calls: number;
  total: number;
}

export interface TokenTimelineFreshness {
  /** `complete`, `partial`, or `unavailable`. */
  status: string;
  asOf: string | null;
  warning: string | null;
  sources: string[];
}

/** One project/week line for routes that had a better candidate at admission. */
export interface BetterCandidateUsageLine {
  project: string;
  weekStart: string;
  weekEnd: string;
  calls: number;
  tokens: number;
  costUsd: number | null;
  allModelsPriced: boolean;
}

export interface TokenTimelineCell {
  project: string;
  bucketStart: string;
  bucketEnd: string;
  calls: number;
  input: number;
  output: number;
  cacheRead: number;
  cacheWrite: number;
  total: number;
  dollars: number | null;
  allModelsPriced: boolean;
  /** Category split; agentTokens + supportingTokens + orchestratorTokens === total. */
  agentTokens: number;
  supportingTokens: number;
  orchestratorTokens: number;
}

export interface TokenTimelineProject {
  project: string;
  calls: number;
  input: number;
  output: number;
  cacheRead: number;
  cacheWrite: number;
  total: number;
  dollars: number | null;
  allModelsPriced: boolean;
  peakBucketStart: string | null;
  peakBucketTotal: number;
  lastActivity: string | null;
  /**
   * Per-project token split. `agentTokens` is coding-agent runs, `supportingTokens`
   * is post-processing / aspect loops, `orchestratorTokens` is orchestrator
   * meta-turns. They add up to `total` so the table can carry a
   * Total / davon Agent / davon Orchestrator breakdown (AGT-2038).
   */
  agentTokens: number;
  supportingTokens: number;
  orchestratorTokens: number;
  /** Executing hosts of the project's window total, largest first (AGT-2986). */
  hosts?: TokenTimelineHostShare[];
}

export interface WorkspaceExpensiveJobsResponse {
  jobs: WorkspaceExpensiveJob[];
}

export interface WorkspaceExpensiveJob {
  project: string;
  jobId: string;
  title: string;
  state: string | null;
  category: string;
  totalTokens: number;
  calls: number;
  lastActivity: string | null;
  lastModel: string | null;
}

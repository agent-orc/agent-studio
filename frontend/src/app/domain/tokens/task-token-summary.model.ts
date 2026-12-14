/**
 * Per-task token rollup and its per-call rows. Mirrors backend
 * `TaskTokenSummary`. Shared by the task model, the run timeline and the
 * token surfaces (AGT-5001, frontend layering slice F04).
 */

interface TaskTokenCall {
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

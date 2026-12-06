/**
 * The part of `GET /api/operator/capacity` (OP-5, docs/operations/operator-api.md
 * "Capacity") the usage detail reads. Read-only; reading it never changes routing.
 */
export type CapacityOutcome = 'fallback' | 'wait' | 'throttle';

/** A Ready card whose next pickup would not run its configured route at the current quota. */
export interface CapacityQueuedCard {
  project: string;
  cardKey: string;
  title: string | null;
  configuredCli: string | null;
  configuredModel: string | null;
  configuredThinkingLevel: string | null;
  outcome: CapacityOutcome | string;
  targetCli: string | null;
  targetModel: string | null;
  targetThinkingLevel: string | null;
  reason: string;
  /** When a wait asks again or a fallback may return to the configured route. */
  nextResetAt: string | null;
}

/** One review executor's adaptive parallelism recommendation (AGT-4653). */
export interface ReviewHostParallelism {
  runnerId: string;
  hostId: string;
  machineKey: string;
  action: 'hold' | 'raise' | 'lower' | string;
  recommendedParallelism: number;
  reason: string;
  gateColocated: boolean;
  planeCpuCores: number | null;
  loadPerCore: number | null;
}

/** Live adaptive review-parallelism settings and per-executor recommendations (AGT-4653). */
export interface ReviewParallelismSnapshot {
  evaluatedAt: string;
  queueDepth: number;
  queueStagnant: boolean;
  baselineParallelism: number;
  raiseQueueDepthThreshold: number;
  defaultRaiseQueueDepthThreshold: number;
  raiseOnStagnation: boolean;
  gateReserveCores: number;
  hosts: ReviewHostParallelism[];
}

export interface OperatorCapacityResponse {
  /** Absent on a backend older than AGT-3584. */
  queuedCards?: CapacityQueuedCard[];
  /** Absent for a project-scoped reader and on a backend older than AGT-4653. */
  reviewParallelism?: ReviewParallelismSnapshot | null;
}

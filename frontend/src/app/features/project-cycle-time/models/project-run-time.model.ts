import type { CycleTimeAggregate, FlowDimensionAggregate } from './project-cycle-time.model';

/**
 * Wire model of `GET /api/projects/{project}/cycle-time/run-time`,
 * `.../run-time/cards` and `.../run-time/tasks/{taskKey}`. Mirrors
 * `backend/Features/Projects/CycleTime/RunTime/*` records (camelCase on the wire).
 */

export type RunTimeCategory = 'build' | 'tests' | 'lintGuards' | 'e2e' | 'other' | 'preparation' | 'model';

/** Display and attribution order; the backend uses the same order. */
export const RUN_TIME_CATEGORIES: readonly RunTimeCategory[] = ['build', 'tests', 'lintGuards', 'e2e', 'other', 'preparation', 'model'];

export const RUN_TIME_CATEGORY_LABELS: Readonly<Record<RunTimeCategory, string>> = {
  build: 'Build',
  tests: 'Tests',
  lintGuards: 'Lint and guards',
  e2e: 'End-to-end',
  other: 'Other commands',
  preparation: 'Workspace preparation',
  model: 'Model',
};

export type RunTimeAttemptKind = 'coding' | 'review' | 'integration';

export interface RunTimeCategoryShare {
  category: RunTimeCategory | string;
  label: string;
  seconds: number;
  share: number;
}

export interface RunTimeComposition {
  kind: RunTimeAttemptKind;
  attempts: number;
  attemptsWithCommands: number;
  wallSeconds: number;
  p50WallSeconds: number | null;
  p90WallSeconds: number | null;
  categories: RunTimeCategoryShare[];
}

export interface RunTimeDay {
  day: string;
  kind: RunTimeAttemptKind;
  seconds: Partial<Record<RunTimeCategory, number>>;
}

export interface RunTimeCheckRow {
  source: RunTimeAttemptKind;
  name: string;
  category: RunTimeCategory | string;
  /** Null on the row over all hosts. */
  host: string | null;
  count: number;
  p50Seconds: number | null;
  p90Seconds: number | null;
  timeoutShare: number;
  failureShare: number;
  timeouts: number;
  failures: number;
  hours: number;
}

export interface RunTimeLoadBucketRow {
  category: RunTimeCategory | string;
  bucket: string;
  label: string;
  count: number;
  p50Seconds: number | null;
  p90Seconds: number | null;
  timeoutShare: number;
  hours: number;
}

/** Check time at a run-host load of two per thread or more (waiting for CPU); category `all` spans every check. */
export interface RunTimeLoadPressureRow {
  source: RunTimeAttemptKind;
  category: RunTimeCategory | 'all' | string;
  checkHours: number;
  measuredHours: number;
  highLoadHours: number;
  highLoadShare: number;
}

export interface RunTimeCpu {
  runs: number;
  p50Seconds: number | null;
  p90Seconds: number | null;
  meanSeconds: number | null;
  p50QuotaPercent: number | null;
}

export interface RunTimeWorkerResources {
  kind: 'coding' | 'review';
  host: string;
  totalRuns: number;
  cpu: RunTimeCpu;
  memoryRuns: number;
  p50MemoryPeakBytes: number | null;
  p90MemoryPeakBytes: number | null;
  meanMemoryPeakBytes: number | null;
}

export interface RunTimeOutcomeCount {
  outcome: string;
  count: number;
}

export interface RunTimeReviewSummary {
  reviews: number;
  p50WallSeconds: number | null;
  p90WallSeconds: number | null;
  meanAspectUnionSeconds: number | null;
  p50AspectUnionSeconds: number | null;
  meanCategorySums: RunTimeCategoryShare[];
  outcomes: RunTimeOutcomeCount[];
}

export interface RunTimeIntegrationSummary {
  count: number;
  p50Seconds: number | null;
  p90Seconds: number | null;
  failed: number;
}

export interface RunTimeGroupRow {
  kind: RunTimeAttemptKind;
  dimension: 'host' | 'cli' | 'model' | string;
  value: string;
  attempts: number;
  wallSeconds: number;
  categories: RunTimeCategoryShare[];
}

export interface RunTimeCoverage {
  codingAttempts: number;
  codingWithoutCommandEvents: number;
  codingUnfinished: number;
  reviews: number;
  integrationChecks: number;
  oldestComputedAt: string | null;
}

export interface ProjectRunTimeResponse {
  project: string;
  window: string;
  capturedAt: string;
  since: string | null;
  until: string;
  classifierVersion: number;
  coverage: RunTimeCoverage;
  composition: RunTimeComposition[];
  days: RunTimeDay[];
  checks: RunTimeCheckRow[];
  loadBuckets: RunTimeLoadBucketRow[];
  loadPressure: RunTimeLoadPressureRow[];
  cpu: RunTimeCpu;
  workerResources?: RunTimeWorkerResources[];
  review: RunTimeReviewSummary;
  integration: RunTimeIntegrationSummary;
  groups: RunTimeGroupRow[];
}

export interface RunTimeCheck {
  name: string;
  category: RunTimeCategory | string;
  startedAt: string;
  seconds: number;
  exitCode: number | null;
  timedOut: boolean;
  finished: boolean;
  failed: boolean;
  load1: number | null;
  cpuCores: number | null;
}

export interface RunTimeAspect {
  aspect: string;
  model: string | null;
  seconds: number;
}

/** One stored attempt breakdown (per-task route). */
export interface RunTimeBreakdown {
  kind: RunTimeAttemptKind;
  attemptId: string;
  taskKey: string;
  startedAt: string;
  finishedAt: string | null;
  finished: boolean;
  host: string | null;
  cli: string | null;
  model: string | null;
  thinkingLevel: string | null;
  outcome: string | null;
  wallSeconds: number;
  categories: Partial<Record<RunTimeCategory, number>>;
  hasCommandEvents: boolean;
  commandCount: number;
  commandUnionSeconds: number;
  commandSumSeconds: number;
  aspectUnionSeconds: number | null;
  preparationSeconds: number | null;
  cpuSeconds: number | null;
  memoryPeakBytes?: number | null;
  measurementMethod?: 'cgroup' | 'process-tree' | null;
  cpuQuotaPercent: number | null;
  aspects: RunTimeAspect[] | null;
  checks: RunTimeCheck[];
}

export interface ProjectRunTimeTaskResponse {
  project: string;
  taskKey: string;
  capturedAt: string;
  attempts: RunTimeBreakdown[];
}

/** Run-time keys of a card on the cards route, in display order. */
export type RunTimeCardRunKey = 'build' | 'tests' | 'lintGuards' | 'e2e' | 'model' | 'other' | 'integration';
export const RUN_TIME_CARD_RUN_KEYS: readonly RunTimeCardRunKey[] = ['build', 'tests', 'lintGuards', 'e2e', 'model', 'other', 'integration'];

/** Wait keys of a card: the cycle-time report's own waits. */
export type RunTimeCardWaitKey = 'codingSlot' | 'reviewSlot' | 'gateQueue' | 'integrationLane' | 'human';
export const RUN_TIME_CARD_WAIT_KEYS: readonly RunTimeCardWaitKey[] = ['codingSlot', 'reviewSlot', 'gateQueue', 'integrationLane', 'human'];

export const RUN_TIME_CARD_RUN_LABELS: Readonly<Record<RunTimeCardRunKey, string>> = {
  build: 'Build',
  tests: 'Tests',
  lintGuards: 'Lint and guards',
  e2e: 'End-to-end',
  model: 'Model',
  other: 'Other commands',
  integration: 'Integration check',
};

export const RUN_TIME_CARD_WAIT_LABELS: Readonly<Record<RunTimeCardWaitKey, string>> = {
  codingSlot: 'Wait for coding slot',
  reviewSlot: 'Wait for review slot',
  gateQueue: 'Wait for gate host',
  integrationLane: 'Wait for integration lane',
  human: 'Wait for a human',
};

export interface RunTimeStageBuilds {
  stage: RunTimeAttemptKind;
  cards: number;
  cardsWithBuilds: number;
  builds: number;
  p50PerCard: number | null;
  p90PerCard: number | null;
  maxPerCard: number;
  meanPerCard: number | null;
  hours: number;
}

export interface RunTimeCardRow {
  taskId: string;
  taskKey: string;
  watchPath: string;
  title: string;
  completedAt: string;
  codingRuns: number;
  reviews: number;
  codingBuilds: number;
  reviewBuilds: number;
  integrationChecks: number;
  runSeconds: Partial<Record<RunTimeCardRunKey, number>>;
  waitSeconds: Partial<Record<RunTimeCardWaitKey, number>>;
  highLoadCheckSeconds: number;
  measuredCheckSeconds: number;
  machineCycleSeconds: number | null;
}

export interface RunTimeCardDay {
  day: string;
  cards: number;
  runSeconds: Partial<Record<RunTimeCardRunKey, number>>;
  waitSeconds: Partial<Record<RunTimeCardWaitKey, number>>;
}

/** `GET /api/projects/{project}/cycle-time/run-time/cards`: builds per card and run time next to waits. */
export interface ProjectRunTimeCardsResponse {
  project: string;
  window: string;
  capturedAt: string;
  since: string | null;
  until: string;
  cards: number;
  cardsWithRunTime: number;
  builds: RunTimeStageBuilds[];
  reviewsPerCard: CycleTimeAggregate;
  /** The cycle-time report's resource waits for the same window, unchanged. */
  waits: FlowDimensionAggregate[];
  /** The cycle-time report's flow totals (machine cycle, resource wait, human wait, ...). */
  flow: CycleTimeAggregate[];
  days: RunTimeCardDay[];
  rows: RunTimeCardRow[];
}

/** Time sinks of a docs-only card (AGT-4771), in the backend's key names. */
export type RunTimeDocsOnlyStageKey =
  | 'ready' | 'coding' | 'reviewWait' | 'review' | 'integrationWait' | 'integration' | 'human';

export interface RunTimeDocsOnlyStage {
  key: RunTimeDocsOnlyStageKey;
  label: string;
  p50Seconds: number | null;
  p90Seconds: number | null;
  totalSeconds: number;
  share: number;
}

export interface RunTimeDocsOnlyRow {
  taskId: string;
  taskKey: string;
  watchPath: string;
  title: string;
  completedAt: string;
  changedPaths: number | null;
  readySeconds: number;
  codingRuns: number;
  codingSeconds: number;
  codingPreparationSeconds: number;
  codingCheckSeconds: number;
  reviewWaitSeconds: number;
  reviews: number;
  reviewSteps: number;
  reviewAspects: number;
  reviewModels: string[];
  reviewSeconds: number;
  reviewCheckSeconds: number;
  integrationWaitSeconds: number;
  integrationChecks: number;
  integrationSeconds: number;
  humanWaitSeconds: number;
  claimToIntegratedSeconds: number | null;
  costUsd: number;
  tokens: number;
  unpricedCalls: number;
}

/** `GET /api/projects/{project}/cycle-time/run-time/docs-only`: the newest accepted docs-only cards. */
export interface ProjectRunTimeDocsOnlyResponse {
  project: string;
  window: string;
  capturedAt: string;
  since: string | null;
  until: string;
  completedSince: string | null;
  limit: number;
  completedCards: number;
  docsOnlyCards: number;
  excludedCards: number;
  unclassifiedCards: number;
  targetSeconds: number;
  p50ClaimToIntegratedSeconds: number | null;
  p90ClaimToIntegratedSeconds: number | null;
  cardsWithinTarget: number;
  p50CostUsd: number | null;
  totalCostUsd: number;
  stages: RunTimeDocsOnlyStage[];
  largestTimeSinks: RunTimeDocsOnlyStageKey[];
  rows: RunTimeDocsOnlyRow[];
}

/**
 * Wire model of `GET /api/projects/{project}/cycle-time/run-time` and
 * `.../run-time/tasks/{taskKey}`. Mirrors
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

export interface RunTimeCpu {
  runs: number;
  p50Seconds: number | null;
  p90Seconds: number | null;
  meanSeconds: number | null;
  p50QuotaPercent: number | null;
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
  cpu: RunTimeCpu;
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

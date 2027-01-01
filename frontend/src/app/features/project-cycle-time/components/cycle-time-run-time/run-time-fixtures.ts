import type { CycleTimeAggregate } from '../../models/project-cycle-time.model';
import type {
  ProjectRunTimeCardsResponse,
  ProjectRunTimeDocsOnlyResponse,
  ProjectRunTimeResponse,
  RunTimeCategoryShare,
  RunTimeDocsOnlyRow,
} from '../../models/project-run-time.model';

function shares(entries: [string, string, number][]): RunTimeCategoryShare[] {
  const total = entries.reduce((sum, [, , seconds]) => sum + seconds, 0);
  return entries.map(([category, label, seconds]) => ({ category, label, seconds, share: Math.round((seconds / total) * 10_000) / 10_000 }));
}

/** Deterministic run-time report shaped like the 29 Nov to 6 Dec reference week (unit specs and mocked Playwright). */
export function runTimeFixture(): ProjectRunTimeResponse {
  const days = ['2026-11-29', '2026-11-30', '2026-12-01', '2026-12-02', '2026-12-03', '2026-12-04', '2026-12-05'];
  return {
    project: 'Demo',
    window: '7d',
    capturedAt: '2026-12-06T12:00:00Z',
    since: '2026-11-29T12:00:00Z',
    until: '2026-12-06T12:00:00Z',
    classifierVersion: 1,
    coverage: { codingAttempts: 983, codingWithoutCommandEvents: 12, codingUnfinished: 31, reviews: 1000, integrationChecks: 332, oldestComputedAt: '2026-12-06T10:00:00Z' },
    composition: [
      { kind: 'coding', attempts: 983, attemptsWithCommands: 971, wallSeconds: 4_039_200, p50WallSeconds: 2_940, p90WallSeconds: 9_600,
        categories: shares([['build', 'Build', 1_495_000], ['tests', 'Tests', 908_000], ['lintGuards', 'Lint and guards', 794_000],
          ['e2e', 'End-to-end', 226_000], ['other', 'Other commands', 40_000], ['model', 'Model', 576_200]]) },
      { kind: 'review', attempts: 1000, attemptsWithCommands: 1000, wallSeconds: 798_000, p50WallSeconds: 798, p90WallSeconds: 1_510,
        categories: shares([['preparation', 'Workspace preparation', 66_000], ['build', 'Build', 450_000], ['tests', 'Tests', 228_000],
          ['lintGuards', 'Lint and guards', 30_000], ['model', 'Model', 24_000]]) },
    ],
    days: days.flatMap((day, index) => [
      { day: `${day}T00:00:00Z`, kind: 'coding' as const, seconds: { build: 180_000 - index * 12_000, tests: 120_000 - index * 6_000, lintGuards: 100_000 - index * 5_000, e2e: 30_000, model: 70_000 + index * 4_000 } },
      { day: `${day}T00:00:00Z`, kind: 'review' as const, seconds: { preparation: 9_000, build: 64_000, tests: 32_000, lintGuards: 4_000, model: 3_500 } },
    ]),
    checks: [
      { source: 'coding', name: 'agent-check build', category: 'build', host: null, count: 1522, p50Seconds: 720, p90Seconds: 1_500, timeoutShare: 0.4297, failureShare: 0.06, timeouts: 654, failures: 91, hours: 415.2 },
      { source: 'coding', name: 'agent-check build', category: 'build', host: 'agent-runner-01', count: 1522, p50Seconds: 720, p90Seconds: 1_500, timeoutShare: 0.4297, failureShare: 0.06, timeouts: 654, failures: 91, hours: 415.2 },
      { source: 'coding', name: 'agent-check test', category: 'tests', host: null, count: 2210, p50Seconds: 180, p90Seconds: 900, timeoutShare: 0.08, failureShare: 0.21, timeouts: 177, failures: 464, hours: 252.3 },
      { source: 'review', name: 'dotnet build', category: 'build', host: null, count: 1000, p50Seconds: 450, p90Seconds: 700, timeoutShare: 0, failureShare: 0.02, timeouts: 0, failures: 20, hours: 125 },
      { source: 'review', name: 'dotnet build', category: 'build', host: 'kori-docker', count: 975, p50Seconds: 448, p90Seconds: 690, timeoutShare: 0, failureShare: 0.02, timeouts: 0, failures: 19, hours: 121.9 },
    ],
    loadBuckets: [
      { category: 'build', bucket: 'below-1x', label: 'below 1x threads', count: 210, p50Seconds: 360, p90Seconds: 520, timeoutShare: 0, hours: 22.1 },
      { category: 'build', bucket: '1x-2x', label: '1x to 2x threads', count: 330, p50Seconds: 540, p90Seconds: 1_100, timeoutShare: 0.06, hours: 55.4 },
      { category: 'build', bucket: '2x-4x', label: '2x to 4x threads', count: 420, p50Seconds: 900, p90Seconds: 1_500, timeoutShare: 0.25, hours: 118.3 },
      { category: 'build', bucket: '4x-8x', label: '4x to 8x threads', count: 330, p50Seconds: 1_260, p90Seconds: 1_500, timeoutShare: 0.41, hours: 112.4 },
      { category: 'build', bucket: 'above-8x', label: 'above 8x threads', count: 232, p50Seconds: 1_500, p90Seconds: 1_500, timeoutShare: 0.55, hours: 96.7 },
    ],
    loadPressure: [
      { source: 'coding', category: 'all', checkHours: 1_007, measuredHours: 980, highLoadHours: 512.4, highLoadShare: 0.5229 },
      { source: 'coding', category: 'build', checkHours: 415.2, measuredHours: 404.9, highLoadHours: 327.4, highLoadShare: 0.8086 },
      { source: 'review', category: 'all', checkHours: 230, measuredHours: 226, highLoadHours: 61, highLoadShare: 0.2699 },
    ],
    cpu: { runs: 940, p50Seconds: 1_830, p90Seconds: 6_200, meanSeconds: 2_400, p50QuotaPercent: 300 },
    workerResources: [
      { kind: 'coding', host: 'agent-runner-01', totalRuns: 983,
        cpu: { runs: 940, p50Seconds: 1_830, p90Seconds: 6_200, meanSeconds: 2_400, p50QuotaPercent: 300 },
        memoryRuns: 805, p50MemoryPeakBytes: 6_871_947_674, p90MemoryPeakBytes: 9_663_676_416, meanMemoryPeakBytes: 7_516_192_768 },
      { kind: 'review', host: 'kori-docker', totalRuns: 975,
        cpu: { runs: 602, p50Seconds: 421, p90Seconds: 870, meanSeconds: 495, p50QuotaPercent: null },
        memoryRuns: 601, p50MemoryPeakBytes: 2_147_483_648, p90MemoryPeakBytes: 4_294_967_296, meanMemoryPeakBytes: 2_684_354_560 },
      { kind: 'review', host: 'runner-02', totalRuns: 25,
        cpu: { runs: 0, p50Seconds: null, p90Seconds: null, meanSeconds: null, p50QuotaPercent: null },
        memoryRuns: 0, p50MemoryPeakBytes: null, p90MemoryPeakBytes: null, meanMemoryPeakBytes: null },
    ],
    review: {
      reviews: 1000, p50WallSeconds: 798, p90WallSeconds: 1_510, meanAspectUnionSeconds: 24, p50AspectUnionSeconds: 21,
      meanCategorySums: shares([['build', 'Build', 450], ['tests', 'Tests', 426], ['lintGuards', 'Lint and guards', 84], ['preparation', 'Workspace preparation', 66], ['model', 'Model', 72]]),
      outcomes: [{ outcome: 'Pass', count: 395 }, { outcome: 'ProductFailure', count: 310 }, { outcome: 'ReviewInfra', count: 194 }, { outcome: 'IntegrationBranchDefect', count: 101 }],
    },
    integration: { count: 332, p50Seconds: 432, p90Seconds: 780, failed: 21 },
    groups: [
      { kind: 'coding', dimension: 'host', value: 'agent-runner-01', attempts: 971, wallSeconds: 4_039_200, categories: shares([['build', 'Build', 36], ['tests', 'Tests', 22], ['lintGuards', 'Lint and guards', 20], ['model', 'Model', 14]]) },
      { kind: 'coding', dimension: 'cli', value: 'codex', attempts: 820, wallSeconds: 3_500_000, categories: shares([['build', 'Build', 40], ['model', 'Model', 9]]) },
      { kind: 'coding', dimension: 'cli', value: 'claude', attempts: 151, wallSeconds: 539_200, categories: shares([['build', 'Build', 30], ['model', 'Model', 35]]) },
      { kind: 'review', dimension: 'host', value: 'kori-docker', attempts: 975, wallSeconds: 780_000, categories: shares([['build', 'Build', 56], ['model', 'Model', 3]]) },
    ],
  };
}

function aggregate(stage: string, label: string, count: number, p50: number, p90: number, total: number): CycleTimeAggregate {
  return { stage, label, kind: 'flow', unit: 'seconds', highlighted: false, count, p50, p90, max: p90 * 2, mean: total / count, total };
}

/** Builds and waits per card shaped like the reference week: 323 cards, 1,522 coding builds, review-slot median 5.9 h. */
export function runTimeCardsFixture(): ProjectRunTimeCardsResponse {
  const days = ['2026-11-30', '2026-12-01', '2026-12-02', '2026-12-03', '2026-12-04', '2026-12-05'];
  const rows = Array.from({ length: 30 }, (_, index) => ({
    taskId: `CYC-${100 + index}`,
    taskKey: `CYC-${100 + index}`,
    watchPath: '/srv/demo',
    title: `Card ${index}`,
    completedAt: `${days[index % days.length]}T12:00:00Z`,
    codingRuns: 1 + (index % 3),
    reviews: 2 + (index % 2),
    codingBuilds: 2 + (index % 7),
    reviewBuilds: 2 + (index % 2),
    integrationChecks: 1,
    runSeconds: { build: 2_400 + index * 60, tests: 1_500, lintGuards: 900, e2e: 0, model: 700, other: 60, integration: 430 },
    waitSeconds: { codingSlot: 1_800, reviewSlot: 21_240 + index * 120, gateQueue: 300, integrationLane: 600, human: index % 4 === 0 ? 3_600 : 0 },
    highLoadCheckSeconds: 2_000,
    measuredCheckSeconds: 4_800,
    machineCycleSeconds: 32_000,
  }));
  return {
    project: 'Demo',
    window: '7d',
    capturedAt: '2026-12-06T12:00:00Z',
    since: '2026-11-29T12:00:00Z',
    until: '2026-12-06T12:00:00Z',
    cards: 330,
    cardsWithRunTime: 323,
    builds: [
      { stage: 'coding', cards: 330, cardsWithBuilds: 323, builds: 1_522, p50PerCard: 4, p90PerCard: 9, maxPerCard: 17, meanPerCard: 4.71, hours: 415.2 },
      { stage: 'review', cards: 330, cardsWithBuilds: 318, builds: 905, p50PerCard: 3, p90PerCard: 5, maxPerCard: 9, meanPerCard: 2.85, hours: 125 },
      { stage: 'integration', cards: 330, cardsWithBuilds: 312, builds: 332, p50PerCard: 1, p90PerCard: 2, maxPerCard: 3, meanPerCard: 1.06, hours: 40.1 },
    ],
    reviewsPerCard: { ...aggregate('reviewsPerCard', 'Review attempts per card', 323, 3, 5, 905), kind: 'count', unit: 'count', mean: 2.8 },
    waits: [
      { id: 'reviewSlot', label: 'Review slot', class: 'resourceWait', duration: aggregate('reviewSlot', 'Review slot', 320, 21_240, 61_000, 7_660_000),
        tokens: 0, costUsd: 0, unpricedCalls: 0, costPerCardP50Usd: null, shareOfMachineCycle: 0.66, excluded: false },
      { id: 'codingSlot', label: 'Coding slot', class: 'resourceWait', duration: aggregate('codingSlot', 'Coding slot', 300, 1_800, 9_000, 900_000),
        tokens: 0, costUsd: 0, unpricedCalls: 0, costPerCardP50Usd: null, shareOfMachineCycle: 0.08, excluded: false },
      { id: 'integrationLane', label: 'Integration lane', class: 'resourceWait', duration: aggregate('integrationLane', 'Integration lane', 290, 900, 3_000, 330_000),
        tokens: 0, costUsd: 0, unpricedCalls: 0, costPerCardP50Usd: null, shareOfMachineCycle: 0.03, excluded: false },
    ],
    flow: [aggregate('humanWait', 'Human wait', 80, 3_600, 40_000, 900_000)],
    days: days.map((day, index) => ({
      day: `${day}T00:00:00Z`,
      cards: 50 + index,
      runSeconds: { build: 140_000, tests: 80_000, lintGuards: 50_000, e2e: 8_000, model: 40_000, other: 3_000, integration: 23_000 },
      waitSeconds: { codingSlot: 90_000, reviewSlot: 1_100_000 + index * 50_000, gateQueue: 15_000, integrationLane: 30_000, human: 150_000 },
    })),
    rows,
  };
}

/** Three accepted documentation-only cards (AGT-4771) for unit specs and mocked Playwright. */
export function runTimeDocsOnlyFixture(): ProjectRunTimeDocsOnlyResponse {
  const row = (key: string, day: string, claim: number, cost: number): RunTimeDocsOnlyRow => ({
    taskId: key, taskKey: key, watchPath: '/srv/demo', title: `Docs card ${key}`, completedAt: `${day}T10:00:00Z`,
    changedPaths: 2, readySeconds: 1_200, codingRuns: 1, codingSeconds: 960, codingPreparationSeconds: 240,
    codingCheckSeconds: 300, reviewWaitSeconds: 300, reviews: 1, reviewSteps: 5, reviewAspects: 1,
    reviewModels: ['gpt-5.4-mini'], reviewSeconds: 840, reviewCheckSeconds: 600, integrationWaitSeconds: 120,
    integrationChecks: 1, integrationSeconds: 90, humanWaitSeconds: 0, claimToIntegratedSeconds: claim,
    costUsd: cost, tokens: 1_200_000, unpricedCalls: 0,
  });
  return {
    project: 'Demo', window: '7d', capturedAt: '2026-12-06T12:00:00Z', since: '2026-11-29T12:00:00Z',
    until: '2026-12-06T12:00:00Z', completedSince: null, limit: 20, completedCards: 41, docsOnlyCards: 3,
    excludedCards: 36, unclassifiedCards: 2, targetSeconds: 900,
    p50ClaimToIntegratedSeconds: 2_400, p90ClaimToIntegratedSeconds: 2_880, cardsWithinTarget: 0,
    p50CostUsd: 1.9, totalCostUsd: 5.8,
    stages: [
      { key: 'ready', label: 'Ready before claim', p50Seconds: 1_200, p90Seconds: 1_200, totalSeconds: 3_600, share: 0.3101 },
      { key: 'coding', label: 'Coding round', p50Seconds: 960, p90Seconds: 960, totalSeconds: 2_880, share: 0.2481 },
      { key: 'review', label: 'Review', p50Seconds: 840, p90Seconds: 840, totalSeconds: 2_520, share: 0.2171 },
      { key: 'reviewWait', label: 'Waiting for review', p50Seconds: 300, p90Seconds: 300, totalSeconds: 900, share: 0.0775 },
      { key: 'integrationWait', label: 'Waiting for integration', p50Seconds: 120, p90Seconds: 120, totalSeconds: 360, share: 0.031 },
      { key: 'integration', label: 'Integration', p50Seconds: 90, p90Seconds: 90, totalSeconds: 270, share: 0.0233 },
      { key: 'human', label: 'Human wait', p50Seconds: 0, p90Seconds: 0, totalSeconds: 0, share: 0 },
    ],
    largestTimeSinks: ['ready', 'coding'],
    rows: [row('DOC-3', '2026-12-05', 2_400, 1.9), row('DOC-2', '2026-12-04', 2_880, 2.1), row('DOC-1', '2026-12-03', 2_220, 1.8)],
  };
}

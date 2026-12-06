import type { ProjectRunTimeResponse, RunTimeCategoryShare } from '../../models/project-run-time.model';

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
    cpu: { runs: 940, p50Seconds: 1_830, p90Seconds: 6_200, meanSeconds: 2_400, p50QuotaPercent: 300 },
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

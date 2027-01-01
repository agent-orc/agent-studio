import { expect, test } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { setTheme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * AGT-5851: the prompt admin page lists every project-stored replacement for
 * a pipeline step, including one scoped to a single pipeline type, and names
 * that type next to the project name. One override renders one origin row;
 * two pipeline types with different text render two, each carrying its own
 * type.
 */
const RESULTS_DIR = process.env.JOB_RESULTS_DIR ?? 'test-results';
const PROJECT = 'Fixture Project';
const PROMPT = 'review-code.md';
const json = (body: unknown) => ({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });

function baseOverride(patch: Record<string, unknown>) {
  return {
    projectName: PROJECT,
    stepId: 'aspect-code-quality',
    promptName: PROMPT,
    content: 'Project review',
    orphaned: false,
    matchesDefault: false,
    addedLines: 1,
    removedLines: 1,
    ...patch,
  };
}

function promptDetail(overrides: unknown[]) {
  return {
    name: PROMPT,
    title: 'Review code',
    description: 'Project override',
    group: 'Review',
    hasDefault: true,
    hasOverride: false,
    defaultContent: 'Default review v2',
    overrideContent: null,
    baseDefaultContent: null,
    effectiveContent: 'Default review v2',
    defaultSha: '2cfd8ede',
    baseDefaultSha: null,
    defaultChangedSinceOverride: false,
    overrideUpdatedAt: null,
    slots: [],
    usages: [],
    projectOverrides: overrides,
  };
}

function promptCatalog(overrideCount: number) {
  const calls = { totalCalls: 0, calls7d: 0, lastCalledAt: null, inputTokens: 0, costUsd: 0, costUsd7d: 0,
    unpricedCalls: 0, unpricedCalls7d: 0, currentVersionCalls: 0, isDead: false, daily: [], versions: [] };
  return { overrideDirectory: 'C:/fixtures/overrides', items: [{
    name: PROMPT, title: 'Review code', description: 'Project override', group: 'Review',
    hasDefault: true, hasGlobalOverride: false, hasOverride: true, defaultChangedSinceOverride: false,
    slots: [], usageCount: 1, calls, projectOverrideCount: overrideCount,
  }] };
}

test('prompt page names the pipeline type next to the project name, for one and two overrides', async ({ page }) => {
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  const workspaces = [{
    id: 'WS-1', displayName: 'Fixture Workspace', sortOrder: 0, isDefault: true, color: null,
    createdAt: '2026-07-10T00:00:00Z',
    projects: [{ id: 'PROJ-1', displayName: PROJECT, shortCode: 'FIX', workspaceId: 'WS-1', color: '#7c6cf2',
      cliDefault: null, modelDefault: null, sortOrder: 0, storageLocation: 'C:/fixtures/project', urls: [],
      archived: false, createdAt: '2026-07-10T00:00:00Z' }],
  }];
  const grouped = { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
    review: [], autoReview: [], humanReview: [], completed: [], archive: [] };

  let overrides: unknown[] = [baseOverride({ pipelineTypes: ['bug'] })];
  let overrideCount = 1;

  await page.route('**/api/**', (route) => {
    const url = new URL(route.request().url());
    if (url.pathname === '/api/admin/instructions') return route.fulfill(json({ items: [], owners: [],
      history: { state: 'unavailable', refreshedAt: null, reason: 'n/a', releasesKnown: false }, productStates: null }));
    if (url.pathname === '/api/admin/instructions/detail') return route.fulfill({ status: 404, body: '' });
    if (url.pathname === '/api/admin/git-telemetry') return route.fulfill({ status: 404, body: '' });
    if (url.pathname === '/api/admin/board-source') return route.fulfill({ status: 404, body: '' });
    if (url.pathname.endsWith('/milestones')) return route.fulfill(json({ milestones: [], days: [], summary: { unreadCount: 0,
      openCourseCorrections: [], autonomyShare: null, teamMemberDecisions: 0, ownerDecisions: 0, codeChangeByArea: [] } }));
    if (url.pathname === '/api/v1/studio/auth/status') return route.fulfill(json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null }));
    if (url.pathname === '/api/crash-recovery/pending') return route.fulfill(json({ pending: [] }));
    if (url.pathname === '/api/environment') return route.fulfill(json({ isDev: false, devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false } }));
    if (url.pathname === '/api/v1/studio/runner/status') return route.fulfill(json({ projects: {} }));
    if (url.pathname === '/api/projects/settings') return route.fulfill(json({}));
    if (url.pathname === '/api/cli/quota') return route.fulfill(json({ at: '2026-07-10T00:00:00Z', ttlSeconds: 600, snapshots: [] }));
    if (url.pathname === '/api/cli/usage') return route.fulfill(json({ at: '2026-07-10T00:00:00Z', sessions: [] }));
    if (url.pathname === '/api/tasks/archive') return route.fulfill(json({ items: [], total: 0 }));
    if (url.pathname === '/api/v1/workspaces') return route.fulfill(json(workspaces));
    if (url.pathname === '/api/v1/studio/board') return route.fulfill(json(grouped));
    if (url.pathname === '/api/watch-paths') return route.fulfill(json([{ name: PROJECT, path: 'C:/fixtures/project', rootPath: 'C:/fixtures/project', repositoryPath: 'C:/fixtures/project' }]));
    if (url.pathname === '/api/admin/prompts/coverage') return route.fulfill(json({ items: [], totalSites: 0, coveredSites: 0, pendingSites: 0 }));
    if (url.pathname === '/api/admin/prompts') return route.fulfill(json(promptCatalog(overrideCount)));
    if (url.pathname.endsWith(`/${PROMPT}`)) return route.fulfill(json(promptDetail(overrides)));
    if (url.pathname.endsWith('/visual-evidence')) return route.fulfill(json({ project: PROJECT, capturedAt: '2026-07-10T00:00:00Z', unseenCount: 0, items: [] }));
    if (url.pathname.endsWith('/wiki/pulse')) return route.fulfill(json({
      projectName: PROJECT, baseDir: 'C:/fixtures/project', exists: true, generatedAtUtc: '2026-07-10T00:00:00Z',
      feed: { available: true, reason: null, items: [] }, inbox: { available: true, reason: null, count: 0, items: [] },
      drift: { available: true, reason: null, overallGrade: 'Fresh', areas: [], counts: { fresh: 0, aging: 0, stale: 0, graded: 0 } },
      critical: { available: true, reason: null, count: 0, overallGrade: 'none', items: [] },
    }));
    if (url.pathname.endsWith('/deployment/summary')) return route.fulfill(json({
      project: PROJECT, available: false, reason: 'No history.', source: 'logs/stable-restarts.jsonl',
      lastDeployment: null, pendingCount: null, pendingCommits: [],
    }));
    if (url.pathname.endsWith('/token-usage/reviews')) {
      const metric = { median: null, p90: null, samples: 0, last7d: [], last30d: [] };
      return route.fulfill(json({
        deliveryTokens: metric, deliveryUsd: metric, roundsUntilAcceptance: metric,
        tokensPerAcceptedCard: metric, usdPerAcceptedCard: metric, reviewSharePercent: metric,
        byStepTokens: {}, byStepUsd: {}, byModelLevelTokens: {}, byModelLevelUsd: {},
        acceptedCards: [], reviews: [], warning: null,
      }));
    }
    return route.fulfill(json([]));
  });
  await stubMockedStudioSession(page, { auth: false });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/projects/fixture-project/prompts');

  const promptList = page.getByTestId('prompt-admin-list');
  await expect(promptList).toBeVisible({ timeout: 15_000 });
  await page.getByTestId(`prompt-admin-item-${PROMPT}`).click();

  const origin = page.getByTestId('prompt-admin-detail-origin');
  await expect(origin).toContainText(`${PROJECT} (Bug)`);

  await setTheme(page, 'light');
  await page.getByTestId('prompt-admin-panel').screenshot({
    path: path.join(RESULTS_DIR, 'prompt-pipeline-type-one-override-light--mocked.png'),
  });
  await setTheme(page, 'dark');
  await page.getByTestId('prompt-admin-panel').screenshot({
    path: path.join(RESULTS_DIR, 'prompt-pipeline-type-one-override-dark--mocked.png'),
  });

  // Two pipeline types with different text for the same step: two origin entries.
  overrides = [
    baseOverride({ content: 'Bug-specific review', pipelineTypes: ['bug'] }),
    baseOverride({ content: 'Feature-specific review', pipelineTypes: ['feature'] }),
  ];
  overrideCount = 2;
  await page.reload();
  await expect(promptList).toBeVisible({ timeout: 15_000 });
  await page.getByTestId(`prompt-admin-item-${PROMPT}`).click();
  await expect(origin).toContainText(`${PROJECT} (Bug)`);
  await expect(origin).toContainText(`${PROJECT} (Feature)`);

  await setTheme(page, 'light');
  await page.getByTestId('prompt-admin-panel').screenshot({
    path: path.join(RESULTS_DIR, 'prompt-pipeline-type-two-overrides-light--mocked.png'),
  });
  await setTheme(page, 'dark');
  await page.getByTestId('prompt-admin-panel').screenshot({
    path: path.join(RESULTS_DIR, 'prompt-pipeline-type-two-overrides-dark--mocked.png'),
  });
});

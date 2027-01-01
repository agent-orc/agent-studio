import { expect, test } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { setSettledTheme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

const RESULTS_DIR = process.env.JOB_RESULTS_DIR ?? 'test-results';
const PROJECT = 'Fixture Project';
const STEP = 'aspect-code-quality';
const CURRENT_REVISION = '2cfd8ede';
const PROMPT = 'review-aspect-code-quality.md';
const json = (body: unknown) => ({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });

function baseOverride(type: string, content: string, baseDefaultSha = CURRENT_REVISION) {
  return {
    projectName: PROJECT,
    stepId: STEP,
    promptName: PROMPT,
    pipelineTypes: [type],
    content,
    orphaned: false,
    matchesDefault: false,
    baseDefaultSha,
    defaultChangedSinceOverride: baseDefaultSha !== CURRENT_REVISION,
    addedLines: 1,
    removedLines: 1,
  };
}

type Override = ReturnType<typeof baseOverride>;

function promptDetail(overrides: Override[]) {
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
    defaultSha: CURRENT_REVISION,
    baseDefaultSha: null,
    defaultChangedSinceOverride: false,
    overrideUpdatedAt: null,
    slots: [],
    usages: [],
    projectOverrides: overrides,
  };
}

function promptCatalog(overrides: Override[]) {
  const calls = { totalCalls: 0, calls7d: 0, lastCalledAt: null, inputTokens: 0, costUsd: 0, costUsd7d: 0,
    unpricedCalls: 0, unpricedCalls7d: 0, currentVersionCalls: 0, isDead: false, daily: [], versions: [] };
  return { overrideDirectory: 'C:/fixtures/overrides', items: [{
    name: PROMPT, title: 'Review code', description: 'Project override', group: 'Review',
    hasDefault: true, hasGlobalOverride: false, hasOverride: overrides.length > 0,
    defaultChangedSinceOverride: overrides.some(entry => entry.defaultChangedSinceOverride),
    slots: [], usageCount: 1, calls, projectOverrideCount: overrides.length, projectOverrides: overrides,
  }] };
}

test('prompt catalogue counts overridden prompts and warns only for the outdated pipeline type', async ({ page }) => {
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

  let overrides: Override[] = [];

  await page.route('**/api/**', (route) => {
    const url = new URL(route.request().url());
    if (url.pathname === '/api/admin/instructions') return route.fulfill(json({ items: [], owners: [],
      history: { state: 'unavailable', refreshedAt: null, reason: 'n/a', releasesKnown: false }, productStates: null }));
    if (['/api/admin/instructions/detail', '/api/admin/git-telemetry', '/api/admin/board-source'].includes(url.pathname)) {
      return route.fulfill({ status: 204 });
    }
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
    if (url.pathname === '/api/admin/prompts') return route.fulfill(json(promptCatalog(overrides)));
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
  await page.addInitScript(() => localStorage.setItem('atp.studio.sidebarCollapsed.v1', '1'));
  const promptList = page.getByTestId('prompt-admin-list');
  const origin = page.getByTestId('prompt-admin-detail-origin');
  const banner = page.getByTestId('prompt-admin-project-drift-banner');
  const summary = page.getByTestId('prompt-admin-inheritance-summary');
  const table = page.getByTestId('prompt-admin-project-overrides');
  const rows = table.getByTestId(`prompt-admin-project-override-${PROJECT}-${STEP}`);
  const bug = baseOverride('bug', 'Bug-specific review');
  const feature = baseOverride('feature', 'Feature-specific review');
  const staleBug = baseOverride('bug', 'Shared review', '71b3ae19');
  const currentFeature = baseOverride('feature', 'Shared review');

  for (const [view, entries] of [
    ['one', [bug]],
    ['two', [bug, feature]],
    ['outdated', [staleBug, currentFeature]],
  ] as const) {
    overrides = [...entries];
    await page.setViewportSize({ width: 1280, height: 1000 });
    if (view === 'one') await page.goto('/#/projects/fixture-project/prompts');
    else await page.reload();
    await expect(promptList).toBeVisible({ timeout: 15_000 });
    const collapse = page.getByTestId('project-shell-back');
    if (await collapse.isVisible()) await collapse.click();
    await page.getByTestId(`prompt-admin-item-${PROMPT}`).click();
    await expect(summary).toContainText('1 overridden');
    await expect(summary).toContainText('0 inherited');
    await expect(page.getByTestId(`prompt-admin-override-${PROMPT}`)).toContainText(PROJECT);
    await expect(rows).toHaveCount(entries.length);
    await expect(origin).toContainText(`${PROJECT} (Bug)`);
    if (entries.length === 2) await expect(origin).toContainText(`${PROJECT} (Feature)`);
    if (view === 'outdated') {
      await expect(banner).toContainText(`${PROJECT} (Bug)`);
      await expect(banner).not.toContainText('Feature');
    } else {
      await expect(banner).toHaveCount(0);
    }
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 1000 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        // Scroll only the detail pane so the count stays visible on narrow screens.
        const target = view === 'outdated' ? banner : table;
        await target.evaluate(element => {
          const pane = element.closest('main')!;
          const offset = element.getBoundingClientRect().top - pane.getBoundingClientRect().top;
          pane.scrollTop += offset - (pane.clientHeight - element.clientHeight) / 2;
        });
        await expect(target).toBeInViewport({ ratio: 1 });
        expect(await target.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        await page.screenshot({
          path: path.join(RESULTS_DIR, `prompt-${view}`, `after-${width}-${theme}--mocked.png`),
        });
      }
    }
  }
  expect(await page.pageErrors()).toEqual([]);
  const errors = (await page.consoleMessages()).filter(message => message.type() === 'error');
  expect(errors.map(message => message.text())).toEqual([]);
});

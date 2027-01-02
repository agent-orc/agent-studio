import { test, expect, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { dismissDevErrorDialog, setSettledTheme } from '../helpers/theme';
import { openPane } from '../helpers/task-panes';

/**
 * AGT-5655: a card that may read the web and change files says so on its page
 * and in its run record. Every API request is answered here.
 */
const PROJECT = 'Demo App';
const WATCH_PATH = '/fixtures/demo-app';
const JOB_ID = 'DEMO-12';
const NOW = '2026-12-28T14:00:00.000Z';
const SENTENCE = 'This run may read the web and change files.';

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

function run(index: number, webAccess?: string) {
  return {
    index, intent: index === 1 ? 'start' : 'continue', startedAt: `2026-12-28T1${index}:00:00Z`,
    endedAt: `2026-12-28T1${index}:05:00Z`, status: 'completed', cli: 'claude', exitCode: 0,
    durationSeconds: 300, inputSessionId: null, capturedSessionId: null, resumed: false, reason: null,
    userFollowup: index === 1 ? 'Update the release notes' : 'Compare with the vendor page',
    lineStart: 1, lineEnd: 40, headShaBefore: null, headShaAfter: null, contextRef: null, webAccess,
  };
}

async function installRoutes(page: Page, mode: string, allowWebAccess: boolean, model = 'gpt-6.2-sol'): Promise<void> {
  const task = `/api/tasks/${JOB_ID}`;
  // The first run was recorded before the level existed, so its record has no such field.
  const runs = [run(1), {
    ...run(2, 'web, may change files'),
    cli: 'remote-runner', model, thinkingLevel: 'high',
    routeChange: `codex / ${model} / high. The previous provider reached its quota.`,
  }];
  const card = {
    id: JOB_ID, key: JOB_ID, displayKey: JOB_ID, taskKey: `${WATCH_PATH}::${JOB_ID}`,
    title: 'Compare the release notes with the vendor page', state: '2-ready', order: 1, agent: 'claude',
    cliType: 'claude', mode, allowWebAccess, createdAt: '2026-12-28T11:00:00Z', lastActivity: NOW,
    watchPath: WATCH_PATH, projectName: PROJECT, folderPath: `${WATCH_PATH}/2-ready/${JOB_ID}`,
    sessionName: null, model: 'claude-haiku-4-5', useOwnSession: null, lastUsage: null, execution: null,
    commit: null, commits: [], tags: [], ownerClientId: 'local-default',
  };
  await page.clock.setFixedTime(new Date(NOW));
  await page.route('**:5039/update/status', (route) => json(route, { isRunning: false, behindBy: 0 }));
  await page.route('**/api/**', (route) => json(route, []));
  await page.route('**/healthz', (route) => route.fulfill({ status: 200, contentType: 'text/plain', body: 'ok' }));
  await page.route('**/workbenches**', (route) => json(route, { items: [] }));
  await stubMockedStudioSession(page);
  await page.route('**/hubs/v1/studio/negotiate**', (route) => json(route, {
    connectionId: 'web-access', connectionToken: 'web-access', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', (socket) => {
    socket.onMessage((message) => {
      if (String(message).includes('"protocol"')) socket.send('{}\x1e');
    });
  });
  await page.route('**/api/cli/quota**', (route) => json(route, { at: NOW, ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/cli/usage**', (route) => json(route, { sessions: [] }));
  await page.route('**/api/usage/cockpit**', (route) => json(route, { workspaceId: null, clis: [], cost: null }));
  await page.route('**/api/v1/studio/auth/status', (route) => json(route, {
    profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
  }));
  await page.route('**/api/v1/studio/board**', (route) => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [card], progress: [], failedPickup: [],
    codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
  }));
  await page.route('**/api/watch-paths**', (route) => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/environment**', (route) => json(route, { isDev: false, devTools: {} }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, (route) => json(route, { projects: {} }));
  await page.route(new RegExp(`/api/(?:v1/projects/[^/]+/)?tasks/${JOB_ID}(\\?|$)`), (route) => json(route, {
    info: card, promptMarkdown: 'Compare the notes.', statusMarkdown: '', log: [], promptHistory: [], reviewEvidence: [],
  }));
  await page.route(new RegExp(`${task}/pipeline(\\?|$)`), (route) => json(route, {
    pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
    execution: null, cost: null, config: {},
  }));
  await page.route(new RegExp(`${task}/runs(\\?|$)`), (route) => json(route, {
    runCount: runs.length, firstStartedAt: runs[0].startedAt, lastActivityAt: runs[1].endedAt,
    hasActiveRun: false, runs,
  }));
  await page.route(new RegExp(`${task}/runs/\\d+/commits(\\?|$)`), (route) => json(route, {
    jobId: JOB_ID, runIndex: 2, headShaBefore: null, headShaAfter: null, source: 'wall-clock', commits: [],
  }));
  await page.route(new RegExp(`${task}/session-events(\\?|$)`), (route) => json(route, {
    events: [], sessionChain: [], currentSessionId: null,
  }));
  await page.route(new RegExp(`${task}/plan(\\?|$)`), (route) => json(route, {
    hasPlan: false, source: null, snapshotCount: 0, activeItemId: null,
    softEstimateMedian: null, items: [], unassignedSubActions: [],
  }));
}

async function openCard(page: Page, mode: string, allowWebAccess: boolean, model?: string): Promise<void> {
  await installRoutes(page, mode, allowWebAccess, model);
  await page.goto(`/?job=${JOB_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await dismissDevErrorDialog(page);
  // The run details wait behind More actions (AGT-5859).
  await page.getByTestId('studio-triage-overflow-btn').click({ timeout: 15_000 });
  await page.getByRole('menuitem', { name: 'Show card details' }).click();
  await expect(page.getByTestId('task-header-telemetry')).toBeVisible();
}

/** Writes one picture per theme when a runner asks for evidence. */
async function capture(page: Page, view: string): Promise<void> {
  if (!process.env.JOB_RESULTS_DIR) return;
  const folder = join(process.env.JOB_RESULTS_DIR, view);
  mkdirSync(folder, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setSettledTheme(page, theme);
    await page.screenshot({ path: join(folder, `after-${page.viewportSize()!.width}-${theme}.png`) });
  }
}

/** The text is inside the window and the page does not scroll sideways. */
async function expectFits(page: Page, text: Locator): Promise<void> {
  const { width } = page.viewportSize()!;
  const box = (await text.boundingBox())!;
  expect(box.x).toBeGreaterThanOrEqual(0);
  expect(box.x + box.width).toBeLessThanOrEqual(width);
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
}

let errors: string[];
test.beforeEach(({ page }) => {
  errors = [];
  page.on('pageerror', (error) => errors.push(error.message));
  page.on('console', (message) => { if (message.type() === 'error') errors.push(message.text()); });
});
test.afterEach(() => expect(errors).toEqual([]));

for (const [width, height] of [[1440, 900], [390, 844]] as const) {
  test(`a coding card with web access says what its run may do at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height });
    await openCard(page, 'coding', true);
    await capture(page, 'card-web-access');
    const notice = page.getByTestId('detail-web-access');
    await expect(notice).toHaveText(SENTENCE);
    await expectFits(page, notice);
  });

  test(`the run record shows the level, and an older record still opens at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height });
    await openCard(page, 'coding', true);
    await openPane(page, 'runs');
    await page.getByTestId('activity-runs-open').click();
    const modal = page.getByTestId('runs-modal');
    await modal.getByTestId('run-icon-2').click();
    await modal.getByTestId('run-trigger-detail').evaluate((row) => row.scrollIntoView({ block: 'center' }));
    const route = modal.getByTestId('run-route-change');
    await expect(route).toContainText('codex / gpt-6.2-sol / high. The previous provider reached its quota.');
    await expectFits(page, route);
    expect(await route.evaluate((row) => row.scrollWidth <= row.clientWidth)).toBe(true);
    await capture(page, 'run-route');
    const level = modal.getByTestId('run-web-access');
    await expect(level).toContainText('web, may change files');
    await expect(level).toContainText(SENTENCE);
    await expectFits(page, level);

    await modal.getByTestId('run-icon-1').click();
    await expect(modal.getByTestId('run-popover-1')).toBeVisible();
    await expect(level).toHaveCount(0);
    await expect(route).toHaveCount(0);
    await modal.getByTestId('run-icon-2').click();
    await expect(route).toContainText('The previous provider reached its quota.');
  });
}

test('a long model identifier wraps inside the run details on a phone', async ({ page }) => {
  const model = 'codingmodel'.repeat(7);
  await page.setViewportSize({ width: 390, height: 844 });
  await openCard(page, 'coding', true, model);
  await openPane(page, 'runs');
  await page.getByTestId('activity-runs-open').click();
  const modal = page.getByTestId('runs-modal');
  await modal.getByTestId('run-icon-2').click();
  const route = modal.getByTestId('run-route-change');
  await expect(route).toContainText(model);
  await expectFits(page, route);
  expect(await route.evaluate((row) => row.scrollWidth <= row.clientWidth)).toBe(true);
});

for (const [mode, allowWebAccess] of [['coding', false], ['research', true]] as const) {
  test(`a ${mode} card ${allowWebAccess ? 'with' : 'without'} web access shows no such sentence`, async ({ page }) => {
    await openCard(page, mode, allowWebAccess);
    await expect(page.getByTestId('detail-web-access')).toHaveCount(0);
  });
}

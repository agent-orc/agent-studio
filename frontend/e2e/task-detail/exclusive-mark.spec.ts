import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * AGT-5029 (Owner request 13.12.2026). An operator marks a card "run alone in
 * this project" from the task detail with a written reason, and clears it
 * again with "Allow parallel runs". The board card shows a small "runs alone"
 * marker while the mark is set.
 */
const PROJECT = 'Demo App';
const WATCH_PATH = '/fixtures/demo-app';
const JOB_ID = 'DEMO-9';
const RESULTS = process.env.JOB_RESULTS_DIR ?? 'test-results';
const NOW = '2026-12-13T09:00:00.000Z';
const HIDE_DEV_DIALOG = 'app-error-dialog, app-offline-banner, [data-testid="error-dialog-overlay"] { display: none !important; }';
const REASON = 'Migration touches every module of the scheduler.';

interface Mark { reason: string; by: string; at: string }

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

function card(mark: Mark | null) {
  return {
    id: JOB_ID, key: JOB_ID, displayKey: JOB_ID, taskKey: `${WATCH_PATH}::${JOB_ID}`,
    title: 'Migrate the scheduler settings', state: '2-ready', order: 1, agent: 'codex', cliType: 'codex',
    mode: 'coding', createdAt: '2026-12-12T11:00:00.000Z', lastActivity: NOW, watchPath: WATCH_PATH,
    projectName: PROJECT, folderPath: `${WATCH_PATH}/2-ready/${JOB_ID}`, sessionName: null, model: null,
    useOwnSession: null, lastUsage: null, execution: null, commit: null, commits: [], tags: [],
    ownerClientId: 'local-default', exclusive: mark,
  };
}

/** Mocks Studio around one Ready card whose mark the PUT route changes. */
async function installRoutes(page: Page, writes: unknown[], initial: Mark | null): Promise<void> {
  let mark = initial;
  await page.clock.setFixedTime(new Date(NOW));
  await page.route('**:5039/update/status', route => json(route, { isRunning: false, behindBy: 0 }));
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page);
  await page.route('**/hubs/v1/studio/negotiate**', route => json(route, {
    connectionId: 'exclusive-mark', connectionToken: 'exclusive-mark', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (String(message).includes('"protocol"')) socket.send('{}\x1e');
    });
  });
  await page.route('**/api/cli/quota**', route => json(route, { at: NOW, ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/cli/usage**', route => json(route, { sessions: [] }));
  await page.route('**/api/usage/cockpit**', route => json(route, { workspaceId: null, clis: [], cost: null }));
  await page.route('**/api/v1/studio/auth/status', route => json(route, {
    profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
  }));
  await page.route('**/api/tasks/archive**', route => json(route, { items: [], total: 0, offset: 0, limit: 50 }));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [card(mark)], progress: [], failedPickup: [],
    codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
  }));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/clients', route => json(route, [
    { id: 'local-default', displayName: 'Local', kind: 'agent-instance' },
  ]));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route(new RegExp(`/api/(?:v1/projects/[^/]+/)?tasks/${JOB_ID}(\\?|$)`), route => json(route, {
    info: card(mark), promptMarkdown: 'Migrate the scheduler settings.', statusMarkdown: '',
    log: [], promptHistory: [], reviewEvidence: [],
  }));
  await page.route(new RegExp(`/api/tasks/${JOB_ID}/exclusive(\\?|$)`), route => {
    const body = route.request().postDataJSON() as { exclusive: boolean; reason?: string };
    writes.push({ method: route.request().method(), body });
    const before = mark;
    mark = body.exclusive ? { reason: body.reason ?? '', by: 'human:owner', at: NOW } : null;
    return json(route, { key: JOB_ID, state: '2-ready', exclusive: mark, changed: before?.reason !== mark?.reason });
  });
  await page.route(/\/api\/tasks\/[^/?]+\/pipeline(?:\?.*)?$/, route => json(route, {
    pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
    execution: null, cost: null, config: {},
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/code-review\/list(?:\?.*)?$/, route => json(route, { entries: [] }));
  await page.route(/\/api\/tasks\/[^/?]+\/plan(?:\?.*)?$/, route => json(route, {
    hasPlan: false, source: null, snapshotCount: 0, activeItemId: null,
    softEstimateMedian: null, items: [], unassignedSubActions: [],
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/session-events(?:\?.*)?$/, route => json(route, {
    events: [], sessionChain: [], currentSessionId: null,
  }));
}

/** The task action menu of the open card, in the Studio shell or the classic detail header. */
function overflowButton(page: Page) {
  return page.locator('[data-testid="studio-triage-overflow-btn"]:visible, [data-testid="triage-overflow-btn"]:visible').first();
}

function menuItem(page: Page, id: string) {
  return page.locator(`[data-testid$="triage-overflow-item-${id}"]:visible`).first();
}

test('the task detail marks a card to run alone with a reason and allows parallel runs again', async ({ page }, testInfo) => {
  const writes: unknown[] = [];
  await installRoutes(page, writes, null);
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto(`/?job=${JOB_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await page.addStyleTag({ content: HIDE_DEV_DIALOG });
  await dismissDevErrorDialog(page);
  mkdirSync(RESULTS, { recursive: true });

  await expect(overflowButton(page)).toBeVisible({ timeout: 30_000 });
  await overflowButton(page).click();
  const runAlone = menuItem(page, 'exclusive-on');
  await expect(runAlone).toHaveText(/Run alone in project/);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    const path = join(RESULTS, `exclusive-mark-action-menu-${theme}--mocked.png`);
    await page.screenshot({ path });
    await testInfo.attach(`Action menu ${theme}`, { path, contentType: 'image/png' });
  }
  await runAlone.click();

  const reason = page.getByTestId('confirm-dialog-reason-input');
  await expect(reason).toBeVisible();
  const confirm = page.getByTestId('confirm-dialog-confirm');
  await reason.fill('short');
  await expect(confirm).toBeDisabled();
  await reason.fill(REASON);
  await expect(confirm).toBeEnabled();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    const path = join(RESULTS, `exclusive-mark-reason-dialog-${theme}--mocked.png`);
    await page.screenshot({ path });
    await testInfo.attach(`Reason dialog ${theme}`, { path, contentType: 'image/png' });
  }
  await confirm.click();
  await expect.poll(() => writes.length).toBe(1);
  expect(writes[0]).toEqual({ method: 'PUT', body: { exclusive: true, reason: REASON } });

  // After the write the card reloads with the mark and offers to clear it.
  await expect(async () => {
    // Escape closes a menu left open by the previous attempt; with no menu
    // open it would close the card itself.
    if (await overflowButton(page).getAttribute('aria-expanded') === 'true') await page.keyboard.press('Escape');
    await overflowButton(page).click();
    await expect(menuItem(page, 'exclusive-off')).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 20_000 });
  await expect(menuItem(page, 'exclusive-off')).toContainText('Allow parallel runs');
  await menuItem(page, 'exclusive-off').click();
  await expect.poll(() => writes.length).toBe(2);
  expect(writes[1]).toEqual({ method: 'PUT', body: { exclusive: false } });
});

test('the board card shows the runs alone marker in both themes', async ({ page }, testInfo) => {
  await installRoutes(page, [], { reason: REASON, by: 'human:owner', at: NOW });
  // A registered project keeps the first-run settings drawer off the board.
  await page.route(/\/api\/v1\/projects(\?|$)/, route => json(route, [{ id: 'demo-app', archived: false }]));
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.addInitScript(() => {
    localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
      v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
    }));
  });
  await page.goto('/?includeFixtures=true', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await page.addStyleTag({ content: HIDE_DEV_DIALOG });

  const marker = page.getByTestId('task-card-exclusive');
  await expect(marker).toBeVisible({ timeout: 30_000 });
  await expect(marker).toContainText('runs alone');
  mkdirSync(RESULTS, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    const path = join(RESULTS, `exclusive-mark-board-card-${theme}--mocked.png`);
    await page.getByTestId('lane-2-ready').screenshot({ path });
    await testInfo.attach(`Board marker ${theme}`, { path, contentType: 'image/png' });
  }
});

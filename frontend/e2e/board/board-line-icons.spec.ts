import { expect, test, type Page, type Route } from '@playwright/test';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { mkdirSync } from 'node:fs';
import * as path from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5426: lanes and board controls draw line icons in the lane or text colour
 * instead of emoji. Fully mocked, both themes, desktop and phone width.
 */

const PROJECT = 'line-icons';
const WATCH_PATH = '/fixtures/line-icons';
const DESKTOP = { width: 1440, height: 900 };
const PHONE = { width: 390, height: 844 };
const THEMES = ['light', 'dark'] as const;
const EMOJI = /\p{Emoji_Presentation}|\uFE0F/u;
const RESULTS_DIR = process.env.JOB_RESULTS_DIR?.trim()
  ? path.resolve(process.env.JOB_RESULTS_DIR)
  : path.resolve('test-results', 'board-line-icons');

/** The lanes the board shows for this fixture, with icon and tone. */
const LANES = [
  { state: '2-ready', icon: 'box', tone: 'ready' },
  { state: '1-preparation', icon: 'clipboard-list', tone: 'preparation' },
  { state: '0-backlog', icon: 'inbox', tone: 'backlog' },
  { state: '3-progress', icon: 'play-circle', tone: 'progress' },
  { state: '4-auto-review', icon: 'scan-check', tone: 'auto-review' },
  { state: '5e-escalated', icon: 'alert-triangle', tone: 'escalated' },
  { state: '5-human-review', icon: 'eye', tone: 'human-review' },
  { state: '6-completed', icon: 'check-circle', tone: 'completed' },
  { state: '7-archive', icon: 'archive', tone: 'archive' },
] as const;

function job(id: string, state: string, title: string, extra: Record<string, unknown> = {}) {
  return {
    id, key: id.toUpperCase(), jobKey: `${WATCH_PATH}::${id}`, taskKey: `${WATCH_PATH}::${id}`, title, state, order: 1,
    agent: 'codex', cliType: 'codex', createdAt: '2026-12-20T07:00:00Z', watchPath: WATCH_PATH,
    projectName: PROJECT, folderPath: `${WATCH_PATH}/.orchestrator/jobs/${state}/${id}`,
    lastActivity: '2026-12-20T07:30:00Z', sessionName: null, model: 'gpt-5-codex', useOwnSession: null,
    lastUsage: null, execution: null, commit: null, commits: [], ownerClientId: 'local-default', tags: [],
    ...extra,
  };
}

const GROUPED = {
  backlog: [job('li-1', '0-backlog', 'Triage the walkthrough findings into cards', { taskType: 'bug' })],
  preparation: [job('li-2', '1-preparation', 'Plan the export of the cycle time table', { mode: 'planning' })],
  orchestratorPrep: [],
  ready: [job('li-3', '2-ready', 'Compare three queue libraries', { mode: 'research' })],
  progress: [job('li-4', '3-progress', 'Fix large avatar uploads timing out on slow links')],
  failedPickup: [], codeNotComplete: [], review: [],
  autoReview: [job('li-5', '4-auto-review', 'Show the runner capacity next to the queue', { tags: ['concern:security'] })],
  escalated: [job('li-6', '5e-escalated', 'Restore the nightly backup job')],
  humanReview: [job('li-7', '5-human-review', 'Approve the release notes for December')],
  completed: [job('li-8', '6-completed', 'Document the narrow board layout')],
  archive: [],
};

async function shot(page: Page, name: string): Promise<void> {
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
  await page.screenshot({ path: path.join(RESULTS_DIR, `${name}--mocked.png`) });
}

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

async function openBoard(page: Page, viewport: { width: number; height: number }): Promise<string[]> {
  const errors: string[] = [];
  page.on('pageerror', (error) => errors.push(error.stack ?? error.message));
  await page.setViewportSize(viewport);
  await page.addInitScript(() => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
    v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
  })));
  await page.route('**/update/status', (route) => json(route, { phase: 'idle', isRunning: false, behindBy: 0 }));
  await page.route('**/hubs/v1/studio/negotiate**', (route) => json(route, {
    connectionId: 'line-icons', connectionToken: 'line-icons', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', (socket) => {
    socket.onMessage((message) => {
      if (message.toString().includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  // Playwright matches the newest route first, so the catch-all comes first.
  await page.route('**/api/**', (route) => json(route, []));
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: WATCH_PATH, workspaces: true });
  await page.route('**/api/crash-recovery/pending', (route) => json(route, { pending: [] }));
  await page.route('**/api/v1/studio/board**', (route) => json(route, GROUPED));
  await page.route(/\/api\/tasks(\?|$)/, (route) => json(route, Object.values(GROUPED).flat()));
  await page.route('**/api/watch-paths**', (route) =>
    json(route, [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]));
  await page.route('**/api/environment**', (route) => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/projects/settings**', (route) => json(route, {}));
  await page.route(/\/api\/projects\/[^/]+\/milestones(\?|$)/, (route) => json(route, fixtureMilestoneList([])));
  await page.route(/\/api\/projects\/[^/]+\/workbenches(\?|$)/, (route) => json(route, {
    projectName: PROJECT, includesHistory: false, count: 0, items: [],
  }));
  await page.route('**/api/operator/attention', (route) => json(route, { items: [] }));
  await page.route('**/api/operator/backups', (route) => json(route, { state: 'ok', warnings: [], offHost: {} }));
  await page.route('**/api/workbenches*', (route) => json(route, { items: [], count: 0 }));
  await page.route('**/api/clients', (route) => json(route, [{ id: 'local-default', displayName: 'Local', kind: 'agent-instance' }]));
  await page.route(/\/api\/clients\/[^/]+\/telemetry/, (route) => json(route, { points: [], findings: [], window: '14d' }));
  await page.route('**/api/cli/quota**', (route) => json(route, { at: '2026-12-20T08:00:00Z', ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/runner/orchestrator-feed**', (route) => json(route, { entries: [], generatedAtUtc: '2026-12-20T08:00:00Z' }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, (route) => json(route, { projects: {} }));
  await page.goto('/?includeFixtures=true');
  await expect(page.getByTestId('studio-board')).toBeVisible({ timeout: 15_000 });
  await expect(page.getByTestId('task-card').first()).toBeVisible({ timeout: 15_000 });
  return errors;
}

/** Size, colour and distance of one lane header icon, beside the resolved lane token. */
function laneHeader(page: Page, state: string, tone: string) {
  return page.getByTestId(`lane-${state}`).evaluate((lane, laneToneName) => {
    const icon = lane.querySelector('[data-testid^="lane-header-avatar-"] app-icon')!;
    const title = lane.querySelector('[data-testid^="lane-title-"]')!;
    const probe = document.createElement('i');
    probe.style.color = `var(--studio-lane-${laneToneName}-fg)`;
    lane.append(probe);
    const token = getComputedStyle(probe).color;
    probe.remove();
    const box = icon.getBoundingClientRect();
    return {
      name: icon.getAttribute('data-icon'), width: box.width, height: box.height,
      gap: title.getBoundingClientRect().left - box.right,
      stroke: getComputedStyle(icon.querySelector('path')!).stroke, token,
    };
  }, tone);
}

async function expectLane(page: Page, lane: (typeof LANES)[number], theme: string): Promise<void> {
  const header = await laneHeader(page, lane.state, lane.tone);
  const label = `${lane.state} in ${theme}`;
  expect(header.name, label).toBe(lane.icon);
  expect(header.width, label).toBeCloseTo(16, 0);
  expect(header.height, label).toBeCloseTo(16, 0);
  expect(header.gap, label).toBeCloseTo(8, 0);
  expect(header.stroke, label).toBe(header.token);
}

test.beforeAll(() => mkdirSync(RESULTS_DIR, { recursive: true }));

test('the desktop board draws every lane with its line icon', async ({ page }) => {
  const errors = await openBoard(page, DESKTOP);
  for (const theme of THEMES) {
    await setTheme(page, theme);
    for (const lane of LANES) await expectLane(page, lane, theme);
    expect(await page.getByTestId('studio-board').innerText()).not.toMatch(EMOJI);
    await shot(page, `board-icons-1440-${theme}`);
  }
  expect(errors).toEqual([]);
});

test('the phone board draws the shown lane with its line icon', async ({ page }) => {
  const errors = await openBoard(page, PHONE);
  await expect(page.getByTestId('mobile-lane-picker')).toBeVisible();
  await expect(page.getByTestId('studio-board-add-task')).toBeVisible();
  const shown = LANES.find((lane) => lane.state === '2-ready')!;
  for (const theme of THEMES) {
    await setTheme(page, theme);
    await expectLane(page, shown, theme);
    expect(await page.getByTestId('studio-board').innerText()).not.toMatch(EMOJI);
    await shot(page, `board-icons-390-${theme}`);
  }
  expect(errors).toEqual([]);
});

test('the collapsed lane, filters and new card dialog use the same set', async ({ page }) => {
  const errors = await openBoard(page, DESKTOP);
  await page.getByTestId('lane-collapse-3-progress').click();
  await expect(page.getByTestId('lane-rail-3-progress').locator('app-icon[data-icon="play-circle"]')).toBeVisible();

  await page.getByTestId('studio-board-add-task').click();
  await expect(page.getByTestId('create-attach-image').locator('app-icon[data-icon="paperclip"]')).toBeVisible();
  await expect(page.getByTestId('create-dropzone').locator('app-icon[data-icon="image"]')).toBeVisible();
  await expect(page.getByTestId('create-web-access').locator('app-icon[data-icon="globe"]')).toBeVisible();
  for (const theme of THEMES) {
    await setTheme(page, theme);
    await shot(page, `new-card-icons-1440-${theme}`);
  }
  expect(errors).toEqual([]);
});

test('the Style system page shows each icon with its name', async ({ page }) => {
  const errors = await openBoard(page, DESKTOP);
  await page.goto('/#/style-system');
  const icons = page.getByTestId('style-icons');
  await expect(icons).toBeVisible();
  const rows = await icons.locator('li').evaluateAll((items) => items.map((item) => ({
    name: item.textContent?.trim(), icon: item.querySelector('app-icon')?.getAttribute('data-icon'),
  })));
  expect(rows.length).toBeGreaterThan(0);
  for (const row of rows) expect(row.name).toBe(row.icon);
  await icons.scrollIntoViewIfNeeded();
  for (const theme of THEMES) {
    await setTheme(page, theme);
    await shot(page, `style-system-icons-${theme}`);
  }
  expect(errors).toEqual([]);
});

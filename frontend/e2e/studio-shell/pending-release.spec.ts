import { expect, test, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/**
 * AGT-5389: a finished card whose missing release holds back other cards shows
 * in Needs you, is released there, and the waiting card in Ready leads to it.
 * The projection and the refusal of the route are covered in the backend by
 * PendingReleasesTests and OperatorDecisionEndpointTests.
 */
const PROJECT = 'Release fixture';
const WATCH_PATH = '/fixtures/pending-release';
// AGT-5469: the condition that keeps the green deploy policy from releasing the card.
const HOLD = 'The deploy verification of production commit 0b353f4845 is red.';
const NOW = '2026-12-27T09:00:00Z';
const RESULTS = process.env.JOB_RESULTS_DIR ?? join(process.cwd(), 'test-results', 'pending-release');
const RELEASE_ROUTE = /\/api\/tasks\/[^/]+\/release(\?|$)/;

function json(route: Route, body: unknown, status = 200): Promise<void> {
  return route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

function waitingCard(n: number, title: string, target: string, released: boolean) {
  const id = `app-${n}`;
  const key = `APP-${n}`;
  return {
    id, key, displayKey: key, taskKey: `${WATCH_PATH}::${id}`, title, state: '2-ready', order: n, agent: 'codex', cliType: 'codex',
    createdAt: '2026-12-20T09:00:00Z', lastActivity: '2026-12-20T09:00:00Z', watchPath: WATCH_PATH, projectName: PROJECT,
    folderPath: `${WATCH_PATH}/2-ready/${id}`, ownerClientId: 'local-default', commits: [], tags: [],
    references: { dependsOn: [{ key: target, releaseGate: true }], relatedTo: [], blockedBy: [], supersedes: [] },
    waitsOn: {
      blocked: !released, cycleDetected: false, anyWaitingForRelease: !released, releaseTargetKeys: released ? undefined : [target],
      items: [{ key: target, resolved: true, fulfilled: released, releaseGate: true, targetReleased: released, waitingForRelease: !released }],
    },
  };
}

function pendingRelease(key: string, title: string, summary: string, cards: ReturnType<typeof waitingCard>[], canRelease: boolean, policyHold?: string) {
  const since = '2026-12-25T07:00:00Z';
  return {
    id: `release.pending|${PROJECT}|${key}|`, type: 'release.pending', project: PROJECT, cardKey: key, cards: [key], title,
    reason: `${key} is finished but not released. ${cards.length} ${cards.length === 1 ? 'card waits' : 'cards wait'} for its release, ${cards.length} in Ready.`,
    observedAt: since, suggestedOperations: ['card.inspect', 'owner.decide'], isDecision: true,
    pendingRelease: {
      jobId: key.toLowerCase(), watchPath: WATCH_PATH, summary, waitingCount: cards.length, freedCount: cards.length,
      readyCount: cards.length, canRelease, policyHold,
      waitingCards: cards.map(card => ({ key: card.key, title: card.title, project: PROJECT, state: card.state, waitingSince: since, freed: true })),
    },
  };
}

async function install(page: Page, canRelease = true) {
  const state = { released: new Set<string>(), writes: [] as string[], refuse: false };
  const cards = () => [
    waitingCard(1, 'Move the board to the new store', 'LIB-1', state.released.has('LIB-1')),
    waitingCard(2, 'Archive old snapshots', 'LIB-2', state.released.has('LIB-2')),
    waitingCard(3, 'Read snapshots from the new store', 'LIB-2', state.released.has('LIB-2')),
    waitingCard(4, 'Remove the old store', 'LIB-2', state.released.has('LIB-2')),
  ];
  const items = () => {
    const all = cards();
    return [
      pendingRelease('LIB-1', 'Store layout', 'The board layout is now stored per project.', [all[0]], canRelease),
      pendingRelease('LIB-2', 'Snapshot store', 'Snapshots are written to the new store. Existing snapshots stay readable.', all.slice(1), canRelease, HOLD),
    ].filter(item => !state.released.has(item.cardKey));
  };
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    connectionId: 'release-fixture', connectionToken: 'release-fixture', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (typeof message !== 'string') return;
    if (message.includes('"protocol":"json"')) socket.send('{}\u001e');
    if (message.includes('"type":6')) socket.send('{"type":6}\u001e');
  }));
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: WATCH_PATH });
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route('**/api/projects/settings**', route => json(route, {}));
  await page.route('**/api/clients', route => json(route, [{ id: 'local-default', displayName: 'Local', kind: 'agent-instance' }]));
  await page.route('**/api/clients/local-default/defaults**', route => json(route, {}));
  await page.route('**/api/clients/local-default/telemetry**', route => json(route, { points: [], findings: [], window: '14d' }));
  await page.route('**/api/cli/quota**', route => json(route, { at: NOW, ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/runner/orchestrator-feed**', route => json(route, { entries: [], generatedAtUtc: NOW }));
  await page.route('**/api/usage/cockpit*', route => json(route, {
    clis: [], runs: [], slots: [], sources: {}, cost: { currency: 'USD', todayUsd: null, weekUsd: null, projects: [] },
  }));
  await page.route('**/api/workbenches*', route => json(route, { items: [] }));
  await page.route('**/api/operator/backups', route => json(route, {
    state: 'ok', stale: false, generatedAt: NOW, warnings: [], backups: [], offHost: {},
  }));
  await page.route('**/api/operator/attention', route => json(route, { items: items(), count: items().length }));
  await page.route(/\/api\/tasks(\?|$)/, route => json(route, cards()));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: cards(), progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], review: [], humanReview: [], escalated: [], completed: [], archive: [],
  }));
  await page.route(RELEASE_ROUTE, route => {
    const id = /\/tasks\/([^/]+)\/release/.exec(route.request().url())![1];
    state.writes.push(`${route.request().method()} ${id} ${route.request().postData()}`);
    if (state.refuse) return json(route, { error: 'permission-denied', message: 'Releasing needs the production approval right.' }, 403);
    state.released.add(id.toUpperCase());
    return json(route, { released: true });
  });
  return state;
}

async function openBoard(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1400, height: 900 });
  await page.clock.setFixedTime(new Date(NOW));
  await page.addInitScript(() => {
    localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
      v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
    }));
  });
  await page.goto('/?includeFixtures=true', { waitUntil: 'domcontentloaded', timeout: 120_000 });
  await expect(page.getByTestId('studio-board')).toBeVisible({ timeout: 60_000 });
  await dismissDevErrorDialog(page);
}

const boardCard = (page: Page, title: string) => page.getByTestId('task-card').filter({ hasText: title });

async function capture(page: Page, name: string, target: Locator): Promise<void> {
  mkdirSync(RESULTS, { recursive: true });
  for (const [device, viewport] of [
    ['1400', { width: 1400, height: 900 }], ['390', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await target.evaluate(el => el.scrollIntoView({ block: 'center' }));
      expect(await target.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await page.screenshot({ path: join(RESULTS, `${name}-${device}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1400, height: 900 });
}

test.setTimeout(240_000);

test('a waiting card leads to the pending release, and releasing it with the keyboard clears both', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const state = await install(page);
  await openBoard(page);
  await expect(page.getByTestId('studio-attention-count')).toHaveText('2');
  const card = boardCard(page, 'Move the board to the new store');
  await expect(card).toContainText('waits for release: LIB-1');
  await expect(card.getByTestId('release-wait-link')).toHaveText('Show release of LIB-1');
  await capture(page, 'waiting-card', card);

  await card.getByTestId('release-wait-link').focus();
  await page.keyboard.press('Enter');

  await expect(page.getByTestId('decision-question')).toHaveText('Store layout');
  await expect(page.getByTestId('decision-question')).toBeFocused();
  // The release that frees more Ready cards comes first.
  await expect(page.getByTestId('decision-queue-row')).toHaveText(['Snapshot store', 'Store layout']);
  await expect(page.getByTestId('decisions-lane-sum')).toContainText('Pending releases 2');
  const sheet = page.getByTestId('pending-release');
  await expect(sheet.getByTestId('pending-release-summary')).toHaveText('The board layout is now stored per project.');
  await expect(sheet.getByTestId('pending-release-waiting-card')).toHaveText(/APP-1 Move the board to the new store.*Ready · 2 d/);
  await expect(sheet.getByTestId('pending-release-freed')).toHaveText('1 card');
  await expect(sheet.getByTestId('pending-release-policy-hold')).toHaveCount(0);
  await page.getByTestId('decision-queue-row').filter({ hasText: 'Snapshot store' }).click();
  await expect(sheet.getByTestId('pending-release-waiting-card')).toHaveCount(3);
  await expect(sheet.getByTestId('pending-release-policy-hold')).toHaveText(`Not released automatically: ${HOLD}`);
  await capture(page, 'pending-release', sheet);
  await page.getByTestId('decision-queue-row').filter({ hasText: 'Store layout' }).click();

  // Question, waiting card, Release: reachable by Tab alone.
  await expect(page.getByTestId('decision-question')).toBeFocused();
  await page.keyboard.press('Tab');
  await page.keyboard.press('Tab');
  await expect(sheet.getByTestId('pending-release-confirm')).toBeFocused();
  await page.keyboard.press('Enter');

  await expect(page.getByTestId('decision-queue-row')).toHaveText(['Snapshot store']);
  await expect(page.getByTestId('studio-attention-count')).toHaveText('1');
  expect(state.writes).toEqual(['PUT lib-1 {"released":true}']);
  // Back on the board in the same session: the waiting cards were refreshed.
  await page.getByTestId('studio-nav-taskboard').click();
  await expect(card).toBeVisible();
  await expect(card.getByTestId('release-wait-link')).toHaveCount(0);
  await expect(card).not.toContainText('waits for release');
  await expect(boardCard(page, 'Archive old snapshots').getByTestId('release-wait-link')).toBeVisible();
  expect(errors).toEqual([]);
});

test('a refused release keeps the item and shows the reason', async ({ page }) => {
  const state = await install(page);
  state.refuse = true;
  await openBoard(page);
  await boardCard(page, 'Move the board to the new store').getByTestId('release-wait-link').click();
  await page.getByTestId('pending-release-confirm').click();
  await expect(page.getByTestId('pending-release').getByRole('alert')).toHaveText('Releasing needs the production approval right.');
  await expect(page.getByTestId('decision-queue-row')).toHaveCount(2);
  await capture(page, 'release-refused', page.getByTestId('pending-release'));
});

test('a session without the right sees the item, the reason and no release button', async ({ page }) => {
  const state = await install(page, false);
  await openBoard(page);
  await boardCard(page, 'Move the board to the new store').getByTestId('release-wait-link').click();
  await expect(page.getByTestId('pending-release-refusal')).toContainText('You cannot release this card.');
  await expect(page.getByTestId('pending-release-confirm')).toHaveCount(0);
  await expect(page.getByTestId('pending-release-open-card')).toBeVisible();
  await capture(page, 'release-without-right', page.getByTestId('pending-release'));
  expect(state.writes).toEqual([]);
});

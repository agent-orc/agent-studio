import { expect, test, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/**
 * AGT-5391: a team that stands still shows as one item in Needs you and above
 * the team chart, and renewing the permission there clears both. When the
 * cases apply and who may renew is covered in the backend by
 * TeamStandstillPolicyTests and TeamStandstillTests.
 */
const PROJECT = 'Standstill fixture';
const WATCH_PATH = '/fixtures/team-standstill';
const WORKSPACE = 'ws-demo';
const NOW = '2026-12-27T09:00:00Z';
const RESULTS = process.env.JOB_RESULTS_DIR ?? join(process.cwd(), 'test-results', 'team-standstill');
const ENDED = 'The permission of 4 members ended on 23 December.';
const FAILED = 'The last three sessions of Quinn failed: The text for the session was too long.';
const LAST = 'The last session was completed on 23 December at 06:12.';

const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

const MEMBERS = [['quinn', 'Quinn', 'Quality lead', 'active'], ['mara', 'Mara', 'Architecture lead', 'active'],
  ['rowan', 'Rowan', 'Card steward', 'shadow'], ['noa', 'Noa', 'Cost', 'active']] as const;

function member([id, name, title, state]: typeof MEMBERS[number]) {
  const descriptor = { title, charter: `Works as ${title}.`, cadence: { report: 'P1D' }, budget: { tokensPerWeek: 60_000 }, attributes: {} };
  return { id, title: name, aspect: title, kind: 'team-member', revision: '1', adoptableRevision: null, descriptor,
    activation: { teamMemberId: id, instanceId: id, roleId: id, name, displayName: name, handle: `@${id}`, state, descriptor,
      descriptorRevision: '1', activationRevision: 1, place: { kind: 'workspace', id: WORKSPACE }, attributes: {},
      allowance: { tokensPerWeek: 60_000 }, history: [] } };
}

type Kind = 'permission-ended' | 'sessions-failed';

async function install(page: Page, options: { kinds: Kind[]; canRenew?: boolean }) {
  const state = { kinds: options.kinds, verified: false, refuse: false, writes: [] as string[] };
  const standstill = () => state.kinds.length ? {
    workspaceId: WORKSPACE, workspaceName: 'Demo workspace', sinceUtc: '2026-12-23T10:40:00Z', lastCompletedAtUtc: '2026-12-23T06:12:00Z',
    lastCompletedText: LAST, renewalDuration: '7-days', canRenew: options.canRenew ?? true,
    cases: state.kinds.map(kind => kind === 'permission-ended'
      ? { kind, text: ENDED, instanceIds: MEMBERS.map(([id]) => id) } : { kind, text: FAILED, instanceIds: ['quinn'] }),
  } : null;
  const items = () => {
    const facts = standstill();
    return facts ? [{ id: `team-standstill|${WORKSPACE}|${state.kinds.join('+')}`, type: 'team-standstill', isDecision: true, project: null,
      cardKey: null, cards: [], title: 'The team stands still', reason: [...facts.cases.map(entry => entry.text), LAST].join('\n'),
      observedAt: facts.sinceUtc, suggestedOperations: ['owner.decide'], teamStandstill: facts,
      evidence: [{ label: 'Team page', href: `/workspace/team?tab=people&workspace=${WORKSPACE}` }] }] : [];
  };
  await page.route('**/hubs/v1/studio/negotiate**', route => json(route, {
    connectionId: 'standstill', connectionToken: 'standstill', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (typeof message !== 'string') return;
    if (message.includes('"protocol":"json"')) socket.send('{}\u001e');
    if (message.includes('"type":6')) socket.send('{"type":6}\u001e');
  }));
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: WATCH_PATH });
  await page.route(url => ['/api/v1/workspaces', '/api/workspaces'].includes(url.pathname), route => json(route, [{
    id: WORKSPACE, displayName: 'Demo workspace', sortOrder: 0, isDefault: true, color: null, createdAt: '2026-11-10T00:00:00Z',
    projects: [{ sourceType: 'local-folder', id: 'PROJ-1', displayName: PROJECT, shortCode: 'APP', workspaceId: WORKSPACE, color: null,
      cliDefault: null, modelDefault: null, sortOrder: 0, storageLocation: WATCH_PATH, repositoryPath: null, rootPath: null,
      repositoryUrl: null, urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' }],
  }]));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]));
  await page.route(url => url.pathname.endsWith('/milestones'), route => json(route, fixtureMilestoneList([])));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route('**/api/projects/settings**', route => json(route, {}));
  await page.route('**/api/clients/local-default/defaults**', route => json(route, {}));
  await page.route('**/api/clients/local-default/telemetry**', route => json(route, { points: [], findings: [], window: '14d' }));
  await page.route('**/api/cli/quota**', route => json(route, { at: NOW, ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/runner/orchestrator-feed**', route => json(route, { entries: [], generatedAtUtc: NOW }));
  await page.route('**/api/usage/cockpit*', route => json(route, {
    clis: [], runs: [], slots: [], sources: {}, cost: { currency: 'USD', todayUsd: null, weekUsd: null, projects: [] } }));
  await page.route('**/api/workbenches*', route => json(route, { items: [] }));
  await page.route('**/api/operator/backups', route => json(route, {
    state: 'ok', stale: false, generatedAt: NOW, warnings: [], backups: [], offHost: {} }));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], review: [], humanReview: [], escalated: [], completed: [], archive: [] }));
  await page.route('**/api/operator/attention', route => json(route, { items: items(), count: items().length }));
  const team = `**/api/workspaces/${WORKSPACE}/team-members`;
  await page.route(team, route => json(route, { workspaceId: WORKSPACE, teamMembers: MEMBERS.map(member), modelCategories: [],
    permissionEndsAtUtc: state.kinds.includes('permission-ended') ? '2026-12-23T10:40:00Z' : '2027-01-03T09:00:00Z',
    permissionDuration: '7-days', standstill: standstill() }));
  await page.route(`${team}/budget`, route => json(route, { poolTokens: 1_200_000, usedTokens: 0, startUtc: '2026-12-21T00:00:00Z',
    endUtc: '2026-12-28T00:00:00Z', teamMembers: {} }));
  await page.route(`${team}/quinn/sheet`, route => json(route, { experience: 12, rank: 'Member', eligibility: 'Rank does not change grants', windows: [],
    revisions: [], value: null, sessions: [
      { key: 's-1', wakeCause: 'base-rhythm', state: 'waiting', reason: 'permission-ended', createdAtUtc: '2026-12-27T06:00:00Z',
        lastNoCallAtUtc: null, noCalls: [], reasonText: 'The permission of this member has ended.', waitingSinceUtc: '2026-12-23T12:00:00Z' },
      { key: 's-0', wakeCause: 'base-rhythm', state: 'completed', reason: null, createdAtUtc: '2026-12-23T06:00:00Z', lastNoCallAtUtc: null, noCalls: [] }] }));
  await page.route(`**/api/versions/history/team/${WORKSPACE}`, route => json(route, { kind: 'team', id: WORKSPACE, current: null, entries: [] }));
  await page.route(url => url.pathname.endsWith('/auth/step-up'), route => { state.verified = true; return route.fulfill({ status: 204 }); });
  await page.route(`${team}/renew-grants`, route => {
    state.writes.push(route.request().method());
    if (state.refuse) return json(route, { error: 'grant-store-unavailable', message: 'The permission store cannot be written.' }, 503);
    if (!state.verified) return json(route, { error: 'step-up-required' }, 403);
    state.kinds = state.kinds.filter(kind => kind !== 'permission-ended');
    return json(route, { grants: [], skipped: [] });
  });
  return state;
}

async function openNeedsYou(page: Page): Promise<Locator> {
  await page.setViewportSize({ width: 1400, height: 900 });
  await page.clock.setFixedTime(new Date(NOW));
  await page.addInitScript(() => {
    if (localStorage.getItem('atp.studio.tabs.v1')) return;
    localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
      v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__' }));
  });
  await page.goto('/?includeFixtures=true', { waitUntil: 'domcontentloaded', timeout: 120_000 });
  // The number of the button counts cards; a team is one of the other decisions it names.
  await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 1/, { timeout: 30_000 });
  await dismissDevErrorDialog(page);
  await page.getByTestId('studio-attention-trigger').click();
  const row = page.getByTestId('decision-waiting-row');
  await expect(row).toHaveCount(1);
  return row;
}

async function openTeam(page: Page): Promise<Locator> {
  await page.evaluate(workspace => { location.hash = `#/workspace/team?tab=people&workspace=${workspace}`; }, WORKSPACE);
  const view = page.getByTestId('team-page');
  await expect(view.getByTestId('team-node-quinn')).toBeVisible();
  return view;
}

async function capture(page: Page, name: string, target: Locator): Promise<void> {
  mkdirSync(RESULTS, { recursive: true });
  for (const [device, viewport] of [['1400', { width: 1400, height: 900 }], ['390', { width: 390, height: 844 }]] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await target.evaluate(element => element.scrollIntoView({ block: 'center' }));
      expect(await target.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await page.screenshot({ path: join(RESULTS, `${name}-${device}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1400, height: 900 });
}

/** The action stands right of the sentences on a wide screen and below them over the full width on a phone. */
async function expectPlacement(page: Page, item: Locator, action: Locator): Promise<void> {
  const boxes = async () => {
    const [lines, button, whole] = await Promise.all([item.getByTestId('team-standstill-last').boundingBox(), action.boundingBox(), item.boundingBox()]);
    return { lines: lines!, button: button!, whole: whole! };
  };
  const wide = await boxes();
  expect(wide.button.x).toBeGreaterThanOrEqual(wide.lines.x + wide.lines.width);
  await page.setViewportSize({ width: 390, height: 844 });
  await expect.poll(async () => { const { lines, button } = await boxes(); return button.y >= lines.y + lines.height; }).toBe(true);
  const phone = await boxes();
  expect(phone.button.width).toBeGreaterThanOrEqual(phone.lines.width - 1);
  expect(phone.button.height).toBeGreaterThanOrEqual(44);
  await page.setViewportSize({ width: 1400, height: 900 });
}

test.setTimeout(240_000);

/** Page and console errors of the running test; the refused renewals are the only failed calls a test asks for. */
let problems: string[] = [];
test.beforeEach(({ page }) => {
  problems = [];
  page.on('pageerror', error => problems.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error' && !message.location().url.endsWith('/renew-grants')) problems.push(`${message.text()} ${message.location().url}`);
  });
});
test.afterEach(() => expect(problems).toEqual([]));

test('renewing with the keyboard and a second factor clears the item, and the tiles show Active again', async ({ page }) => {
  const state = await install(page, { kinds: ['permission-ended', 'sessions-failed'] });
  const row = await openNeedsYou(page);
  await expect(row).toContainText('The team stands still');
  await expect(row.getByTestId('team-standstill-case')).toHaveText([ENDED, FAILED]);
  await expect(row.getByTestId('team-standstill-last')).toHaveText(LAST);
  await expect(row.getByTestId('team-standstill-link')).toHaveCount(0);
  const renew = row.getByRole('button', { name: 'Renew for 7 days' });
  await expectPlacement(page, row.getByTestId('team-standstill'), renew);
  await capture(page, 'needs-you-ended', row);

  const team = await openTeam(page);
  await expect(team.getByTestId('team-standstill-case')).toHaveText([ENDED, FAILED]);
  await expect(team.getByRole('button', { name: 'Renew for 7 days' })).toHaveCount(1);
  for (const [id] of MEMBERS) await expect(team.getByTestId(`team-node-${id}`)).toContainText('Permission ended');
  await capture(page, 'team-ended', team.getByTestId('team-standstill'));

  await page.getByTestId('studio-attention-trigger').click();
  state.kinds = ['permission-ended'];
  await page.getByRole('button', { name: 'Refresh', exact: true }).click();
  await expect(row.getByTestId('team-standstill-case')).toHaveText([ENDED]);
  // The title and the renewal are neighbours for the Tab key; the code field takes the focus by itself.
  await row.getByTestId('decision-queue-row').focus();
  await page.keyboard.press('Tab');
  await expect(renew).toBeFocused();
  await page.keyboard.press('Enter');
  const code = row.getByLabel('Authenticator or recovery code');
  await expect(code).toBeFocused();
  await capture(page, 'needs-you-second-factor', row);
  await code.focus();
  await page.keyboard.type('123456');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('decision-waiting-row')).toHaveCount(0);
  await expect(page.getByTestId('studio-attention-trigger')).not.toHaveAccessibleName(/Other decisions/);
  expect(state.writes).toEqual(['POST', 'POST']);

  await openTeam(page);
  await expect(team.getByTestId('team-standstill')).toHaveCount(0);
  await expect(team.getByTestId('team-node-quinn')).toContainText('Active');
  await expect(team.getByTestId('team-node-rowan')).toContainText('Shadow');
  await capture(page, 'team-working', team.getByTestId('team-chart'));
});

test('renewing above the team chart changes the tiles without a reload', async ({ page }) => {
  const state = await install(page, { kinds: ['permission-ended'] });
  state.verified = true;
  await openNeedsYou(page);
  const team = await openTeam(page);
  await team.getByTestId('team-standstill-renew').click();
  await expect(team.getByTestId('team-standstill')).toHaveCount(0);
  await expect(team.getByTestId('team-node-quinn')).toContainText('Active');
});

test('only failed sessions lead to the member and offer no renewal', async ({ page }) => {
  await install(page, { kinds: ['sessions-failed'] });
  const row = await openNeedsYou(page);
  await expect(row.getByTestId('team-standstill-case')).toHaveText([FAILED]);
  await expect(row.getByTestId('team-standstill-renew')).toHaveCount(0);
  const link = row.getByRole('link', { name: 'Open the member' });
  await expectPlacement(page, row.getByTestId('team-standstill'), link);
  await capture(page, 'needs-you-failed', row);
  const team = await openTeam(page);
  await expect(team.getByTestId('team-node-quinn')).toContainText('Sessions fail');
  await expect(team.getByTestId('team-node-mara')).toContainText('Active');
  await capture(page, 'team-failed', team.getByTestId('team-standstill'));
  await page.getByTestId('studio-attention-trigger').click();
  await row.getByTestId('decision-queue-row').focus();
  await page.keyboard.press('Tab');
  await expect(link).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/#\/workspace\/team\/quinn\?workspace=ws-demo/);
  await expect(page.getByTestId('team-member-page').getByRole('heading', { level: 1 })).toContainText('Quinn');
});

test('a person without the right sees who can renew and no button', async ({ page }) => {
  const state = await install(page, { kinds: ['permission-ended'], canRenew: false });
  const row = await openNeedsYou(page);
  await expect(row.getByTestId('team-standstill-refusal')).toHaveText('Only the owner can renew the permission.');
  await expect(row.getByRole('button', { name: /Renew/ })).toHaveCount(0);
  await capture(page, 'needs-you-without-right', row);
  expect(state.writes).toEqual([]);
});

test('a failed renewal keeps the item and shows the error of the server', async ({ page }) => {
  const state = await install(page, { kinds: ['permission-ended'] });
  state.refuse = true;
  const row = await openNeedsYou(page);
  await row.getByTestId('team-standstill-renew').click();
  await expect(row.getByRole('alert')).toHaveText('The permission store cannot be written.');
  await expect(row.getByTestId('team-standstill-case')).toHaveText([ENDED]);
  await expect(row.getByTestId('team-standstill-renew')).toBeEnabled();
  await capture(page, 'needs-you-renewal-failed', row);
});

test('the Attention shortcuts and the session list of a member state the same in lines of their own', async ({ page }) => {
  await install(page, { kinds: ['permission-ended', 'sessions-failed'] });
  await openNeedsYou(page);
  await page.getByRole('button', { name: 'Attention shortcuts' }).click();
  const shortcut = page.getByTestId('attention-row');
  await expect(shortcut.getByTestId('attention-row-reason')).toHaveText([ENDED, FAILED, LAST].join('\n'), { useInnerText: true });
  await capture(page, 'attention-shortcuts', shortcut);
  await shortcut.getByRole('button', { name: 'Open team page' }).click();
  // The chart with the tiles is on People, not on the Work tab the page opens with.
  await expect(page.getByTestId('team-page').getByTestId('team-node-quinn')).toBeVisible();

  await page.evaluate(workspace => { location.hash = `#/workspace/team/quinn?workspace=${workspace}`; }, WORKSPACE);
  await page.getByTestId('team-member-tabs').getByRole('button', { name: 'Sheet' }).click();
  const sessions = page.getByTestId('team-member-sessions');
  await expect(sessions.getByTestId('team-member-sessions-waiting')).toHaveText('No session since 23 December: The permission of this member has ended.');
  await expect(sessions.getByRole('listitem')).toHaveCount(2);
  await capture(page, 'member-sessions', sessions);
});

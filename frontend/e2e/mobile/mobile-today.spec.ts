import { expect, test, type Page } from '@playwright/test';
import type { NowResponse } from '../../src/app/features/mobile/pages/now/models/now.model';
import { PHONES, boardTraffic, emptyCopy, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5588: the start page `#/m/today` at 390x844. Does anything need me today,
 * what has changed since the last visit on this device, how do my goals stand
 * and does the Studio run. The backend is mocked; each test changes one source.
 *
 * Screenshots of every state in light and dark go to `JOB_RESULTS_DIR/mobile-today/`.
 * `mobile-offline.spec.ts` opens Today from the copy with a real service worker.
 */

const capture = phoneCapture('mobile-today');
/** 09:00 on a Monday. */
const NOW = new Date('2026-12-28T09:00:00Z');
const at = (hours: number) => new Date(NOW.getTime() + hours * 3_600_000).toISOString();
const PROJECT = { project: 'PROJ-001', projectName: 'Fixture Project' };

const question = (id: string, title: string, heldCards?: number) => ({
  occurrenceId: `decision-card.opened|PROJ-001|${id}`, subjectKind: 'card', subjectKey: id, cardKey: id, group: 'questions', title,
  shortText: 'The move needs one day of preparation.', waitingSince: at(-50), project: 'PROJ-001', projectName: 'Fixture Project', heldCards, choices: 2,
});
const QUESTIONS = [question('FIX-1', 'When should the websites move?', 4), ...Array.from({ length: 16 }, (_, index) => question(`FIX-${index + 10}`, `Small question ${index + 1}`))];

const STATE: NowResponse = {
  at: NOW.toISOString(), timeZone: 'UTC', health: { state: 'good', problems: [] },
  counts: { running: 6, waiting: 11, inReview: 4, finishedToday: 5 },
  days: [21, 30, 15, 41, 25, 12, 5].map((finished, index) => ({ date: `2026-12-${22 + index}`, finished })),
  running: [], version: { name: '96', switchedAt: at(-3), healthy: true },
  subscriptions: [
    { provider: 'claude', usedPercent: 42, resetsAt: at(72) }, { provider: 'codex', usedPercent: 71, resetsAt: at(84) },
  ], unavailable: [],
};
const BROKEN: NowResponse = {
  ...STATE, health: { state: 'broken', problems: [{ level: 'broken', text: 'An app of Fixture Project is not reachable.', target: '#/decisions' }] },
};
const goal = (key: string, title: string, state: string, stepsDone: number, next: string) => ({ ...PROJECT, key, title, kind: 'goal', state, steps: 4, stepsDone, next });
const TEAM = {
  team: { state: 'working', permission: 'ending', permissionEndsAt: at(23), canRenew: true, members: 2, workingMembers: 2 },
  goals: [
    goal('FIX-G1', 'A new version every day', 'running', 2, 'The check takes 20 minutes'),
    { ...goal('FIX-G2', 'The websites run on the new server', 'waiting-for-owner', 3, 'The websites move'), waitsFor: 'Your date for the move' },
    goal('FIX-G3', 'Decide and read on the phone', 'running', 3, 'The last page'),
    { ...PROJECT, key: 'FIX-G4', title: 'The Studio stays fast', kind: 'limit', state: 'healthy' },
  ],
  members: [
    { id: 'prs_jordan', name: 'Jordan', role: 'Quality lead', department: 'quality', state: 'working' },
    { id: 'prs_quinn', name: 'Quinn', role: 'Surveyor', department: 'product', state: 'working' },
  ],
  activity: [{ at: at(-1), member: 'prs_jordan', text: 'The check for a new version takes 34 minutes, before 52.' }],
};
const DOCUMENT = { key: null, kind: 'concept', sentence: '', minutes: 3, questions: 0, current: true };
const DOCUMENTS = ['Two servers', 'Costs of the week', 'One menu'].map((title, index) => ({ ...DOCUMENT, id: `doc-${index}`, title, updatedAt: at(-2) }));

interface Backend {
  now: NowResponse | null;
  questions: typeof QUESTIONS | null;
  team: unknown;
  documents: typeof DOCUMENTS | null;
  offline: boolean;
}
const NORMAL: Backend = { now: STATE, questions: QUESTIONS, team: TEAM, documents: DOCUMENTS, offline: false };
const CALM_TEAM = { ...TEAM, team: { ...TEAM.team, permission: 'valid', permissionEndsAt: at(90) } };

test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', timezoneId: 'UTC' });

async function prepare(page: Page, change: Partial<Backend> = {}, theme: 'light' | 'dark' = 'light') {
  const boot = await mockBackend(page);
  const backend: Backend = { ...NORMAL, ...change };
  await page.clock.install({ time: NOW });
  await setTheme(page, theme);
  const serve = (address: string | RegExp, body: () => unknown) => page.route(address, route => {
    if (backend.offline) return route.abort('internetdisconnected');
    const answer = body();
    return answer === null ? route.fulfill({ status: 503, body: '' }) : json(route, answer);
  });
  await serve('**/api/operator/now', () => backend.now);
  await serve('**/api/operator/attention/brief', () => backend.questions && { counts: {}, unread: 0, items: backend.questions });
  await serve('**/api/workspaces/*/team-members/brief', () => backend.team);
  await serve(/\/api\/workbenches\?view=brief$/, () => backend.documents
    && { count: backend.documents.length, projects: [{ id: 'PROJ-001', name: 'Fixture Project', documents: backend.documents }] });
  return { boot, backend };
}

/** The visit of yesterday, 18:40: twelve cards were finished then nine of them, and one goal had one step less. */
async function visitYesterday(page: Page, backend: Backend): Promise<void> {
  const today = { ...backend };
  await page.clock.setFixedTime(new Date('2026-12-27T18:40:00Z'));
  Object.assign(backend, {
    now: { ...STATE, days: [18, 21, 30, 15, 41, 25, 9].map((finished, index) => ({ date: `2026-12-${21 + index}`, finished })), subscriptions: [] },
    team: { ...CALM_TEAM, goals: [{ ...TEAM.goals[0], stepsDone: 1 }, ...TEAM.goals.slice(1)], activity: [] }, documents: [], questions: [],
  });
  await page.goto('/#/m/today');
  await expect(page.getByTestId('today-first-visit')).toBeVisible();
  await expect(page.getByTestId('today-goal')).toHaveCount(3);
  await expect.poll(() => storedVisit(page)).toMatchObject({ last: { day: { finished: 9 }, steps: { 'PROJ-001/FIX-G1': 1 } } });
  Object.assign(backend, today);
  await page.clock.setFixedTime(NOW);
}

function storedVisit(page: Page): Promise<unknown> {
  return page.evaluate(() => new Promise(resolve => {
    const request = indexedDB.open('atp.studio.mobile.copy');
    request.onsuccess = () => {
      const read = request.result.transaction('entries').objectStore('entries').get('today');
      read.onsuccess = () => { request.result.close(); resolve((read.result as { value: unknown } | undefined)?.value ?? null); };
    };
  }));
}

const title = (page: Page) => page.getByTestId('mobile-page-title');
const changes = (page: Page) => page.getByTestId('today-change');

test('a normal day: two things need me, three changes, the goals and one line about Operations', async ({ page }) => {
  const { boot, backend } = await prepare(page);
  await visitYesterday(page, backend);
  await load(page, '/m');
  await expect(page).toHaveURL(/#\/m\/today$/);
  await expect(page.getByTestId('today-greeting')).toHaveText('Good morning');
  await expect(page.locator('.m-hello-line app-mobile-face img')).not.toHaveJSProperty('naturalWidth', 0);
  await expect(title(page)).toHaveText('Two things need you today');
  await expect(page.getByTestId('today-lead')).toHaveText('Everything else runs. 8 cards were finished since yesterday, 18:40.');
  await expect(page.getByTestId('today-need')).toHaveText([
    /When should the websites move\?\s*4 cards wait for it\. Open for 2 days\./,
    /May the team keep working\?\s*The permission ends tomorrow, 08:00\. Then the team stops\./,
  ]);
  await expect(page.getByTestId('today-others')).toHaveText('16 other decisions can wait');
  await expect(changes(page)).toHaveText([/Version 96 is live\./, /Three new documents are ready\./, /A new version every day: 2 of 4 steps are finished\./]);
  await expect(page.getByTestId('today-goals-heading')).toHaveText('Your goals: 2 of 3 on track');
  await expect(page.getByTestId('today-goal').nth(1)).toContainText(/Waits for you\s*3 of 4 steps\. Next: Your date for the move/);
  await expect(page.getByTestId('today-operations')).toHaveText(/Everything runs\s*6 cards are in work\. Version 96 is live\./);
  for (const id of ['mobile-usage', 'mobile-menu-button', 'today-decide', 'today-others', 'today-operations'])
    expect((await page.getByTestId(id).boundingBox())!.height, `${id} is a 48 px touch target`).toBeGreaterThanOrEqual(48);
  await expectNoHorizontalOverflow(page, 'today');
  expect(boardTraffic(boot)).toEqual([]);
  expect(boot.errors).toEqual([]);
});

test('results of members show with their face, or with the first letter without a portrait', async ({ page }) => {
  const activity = [...TEAM.activity, { at: at(-2), member: 'prs_quinn', text: 'Three cards wait for the same answer.' }];
  const { backend } = await prepare(page, { documents: [], now: { ...STATE, version: null }, team: { ...CALM_TEAM, goals: [], activity } });
  await visitYesterday(page, backend);
  await load(page, '/#/m/today');
  await expect(changes(page)).toHaveCount(2);
  await expect(changes(page).first().locator('img')).not.toHaveJSProperty('naturalWidth', 0);
  await expect(changes(page).nth(1).locator('app-mobile-face')).toHaveText('Q');
  await changes(page).nth(1).getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/team\/member\/prs_quinn$/);
});

test('"Decide now" opens the first question, and Back returns to Today at the same place', async ({ page }) => {
  await prepare(page);
  await load(page, '/#/m/today');
  await page.getByTestId('today-decide').tap();
  await expect(page).toHaveURL(/#\/m\/decide\/decision-card/);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/today$/);

  const scroller = page.getByTestId('mobile-scroll');
  await page.getByTestId('today-goal').last().scrollIntoViewIfNeeded();
  const place = await scroller.evaluate(element => element.scrollTop);
  expect(place).toBeGreaterThan(0);
  await page.getByTestId('today-goal').last().getByRole('link').tap();
  await expect(page.getByTestId('mobile-page-team-goal')).toBeVisible();
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/today$/);
  await expect.poll(() => scroller.evaluate(element => element.scrollTop)).toBe(place);

  await page.getByTestId('today-operations').getByRole('link').tap();
  await expect(title(page)).toHaveText('The technology works');
  await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
  await page.getByTestId('mobile-page-back').tap();
  await expect(title(page)).toHaveText('Two things need you today');

  await page.getByTestId('today-need').nth(1).getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/team$/);
});

test('a day without questions says that nothing needs me', async ({ page }) => {
  const { boot, backend } = await prepare(page, { questions: [], team: CALM_TEAM });
  await visitYesterday(page, backend);
  await load(page, '/#/m/today');
  await expect(title(page)).toHaveText('Nothing needs you today');
  await expect(page.getByTestId('today-lead')).toHaveText('Everything runs. 8 cards were finished since yesterday, 18:40.');
  await expect(page.getByTestId('today-needs')).toHaveCount(0);
  await expect(page.getByTestId('today-others')).toHaveCount(0);
  expect(boot.errors).toEqual([]);
});

test('a broken server is the sentence of the day', async ({ page }) => {
  await prepare(page, { now: BROKEN });
  await load(page, '/#/m/today');
  await expect(title(page)).toHaveText('An app of Fixture Project is not reachable');
  await expect(page.getByTestId('today-lead')).toContainText('Two things need you today.');
  await expect(page.getByTestId('today-needs')).toBeVisible();
  await expect(page.getByTestId('today-operations')).toContainText('An app of Fixture Project is not reachable.');
  await expect(page.getByText('Everything runs')).toHaveCount(0);
});

for (const [name, change, block, message] of [
  ['the decisions', { questions: null, team: CALM_TEAM }, 'today-decisions-state', 'The open decisions could not be loaded.'],
  ['the team', { questions: [], team: null }, 'today-goals-state', 'The goals could not be loaded.'],
  ['the state of the Studio', { questions: [], team: CALM_TEAM, now: null }, 'today-operations-state', 'The state of the Studio could not be loaded.'],
] as const) {
  test(`${name} cannot be read: the block says so and the others stay`, async ({ page }) => {
    const { boot, backend } = await prepare(page, change);
    await load(page, '/#/m/today');
    await expect(page.getByTestId(block)).toContainText(message);
    await expect(page.getByTestId('today-block-failed')).toHaveCount(1);
    await expect(title(page)).toHaveText('Not everything could be checked');
    if (change.team) await expect(page.getByTestId('today-goal')).toHaveCount(3);
    if (!('now' in change)) await expect(page.getByTestId('today-operations')).toContainText('Everything runs');
    Object.assign(backend, { ...NORMAL, team: CALM_TEAM, questions: [] });
    await page.getByTestId('today-block-retry').tap();
    await expect(page.getByTestId('today-block-failed')).toHaveCount(0);
    await expect(title(page)).toHaveText('Nothing needs you today');
    expect(boot.errors).toEqual([]);
  });
}

test('the first visit on a device has nothing to compare with', async ({ page }) => {
  const { boot } = await prepare(page);
  await load(page, '/#/m/today');
  await expect(page.getByTestId('today-first-visit')).toHaveText('This is your first visit on this device. Next time you see here what is new.');
  await expect(page.getByTestId('today-lead')).toHaveText('Everything else runs. 5 cards were finished today.');
  await expect(changes(page)).toHaveCount(0);
  expect(boot.errors).toEqual([]);
});

test('without a connection Today shows its saved copy and does not say that nothing needs me', async ({ page }) => {
  const { boot, backend } = await prepare(page, { questions: [], team: CALM_TEAM });
  await load(page, '/#/m/today');
  await expect(title(page)).toHaveText('Nothing needs you today');
  await expect(page.getByTestId('today-goal')).toHaveCount(3);
  await expect.poll(() => storedVisit(page)).not.toBeNull();
  backend.offline = true;
  await page.reload();
  await expect(page.getByTestId('mobile-state-line')).toHaveText('Offline. State from 09:00.');
  await expect(title(page)).toHaveText('Nothing needed you at the last check');
  await expect(page.getByTestId('today-goal')).toHaveCount(3);
  await expect(page.getByTestId('today-operations')).toContainText('Everything ran at the last check');
  expect(boot.errors).toEqual([]);
});

test('the usage button stands on every main page and marks a week that will not be enough', async ({ page }) => {
  await prepare(page);
  for (const id of ['today', 'decide', 'read', 'team', 'now']) {
    await load(page, `/#/m/${id}`);
    await expect(page.getByTestId('mobile-usage')).toHaveAccessibleName(
      'Tokens this week: Claude 42 percent, Codex 71 percent, above 100 percent at the end at this pace. Show details');
    await expect(page.getByTestId('mobile-usage-ring')).toHaveCount(2);
    await expect(page.getByTestId('mobile-usage-high')).toHaveText('!');
    await expectNoHorizontalOverflow(page, id);
  }
  await page.getByTestId('mobile-usage').tap();
  await expect(page.getByTestId('mobile-usage-provider').nth(1)).toContainText('50 percent of the week is over. At the end: 142 percent at this pace.');
  await page.goBack();
  await expect(page.getByTestId('mobile-usage-sheet')).toHaveCount(0);
  await expect(page).toHaveURL(/#\/m\/now$/);
});

for (const theme of ['light', 'dark'] as const) {
  test(`screenshots of every state in ${theme}`, async ({ page }) => {
    const { boot, backend } = await prepare(page, {}, theme);
    const shot = async (name: string) => {
      await expectNoHorizontalOverflow(page, name);
      await capture(page, `${name}--${theme}`);
    };
    const show = async (change: Partial<Backend>, sentence: string) => {
      Object.assign(backend, NORMAL, change);
      await load(page, '/#/m/today');
      await expect(title(page)).toHaveText(sentence);
    };
    await visitYesterday(page, backend);
    await show({}, 'Two things need you today');
    await expect(changes(page)).toHaveCount(3);
    await shot('01-normal-day');
    await page.getByTestId('mobile-scroll').evaluate(element => element.scrollTo(0, element.scrollHeight));
    await shot('02-normal-day-end');
    await page.getByTestId('mobile-usage').tap();
    await expect(page.getByTestId('mobile-usage-sheet')).toBeVisible();
    await shot('03-usage');
    await page.goBack();
    await show({ questions: [], team: CALM_TEAM }, 'Nothing needs you today');
    await shot('04-nothing-needed');
    await show({ now: BROKEN }, 'An app of Fixture Project is not reachable');
    await shot('05-broken');
    await emptyCopy(page);
    await show({ questions: [], team: null }, 'Not everything could be checked');
    await expect(page.getByTestId('today-goals-state')).toContainText('could not be loaded');
    await shot('06-one-source-fails');
    await emptyCopy(page);
    await show({}, 'Two things need you today');
    await expect(page.getByTestId('today-first-visit')).toBeVisible();
    await shot('07-first-visit');
    backend.offline = true;
    await page.reload();
    await expect(page.getByTestId('mobile-state-line')).toHaveText(/^Offline/);
    await expect(page.getByTestId('today-goal')).toHaveCount(3);
    await shot('08-offline');
    expect(boot.errors).toEqual([]);
  });
}

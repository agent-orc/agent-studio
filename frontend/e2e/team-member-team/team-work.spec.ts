import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { expectNoHorizontalOverflow } from '../helpers/mobile-phone';
import { mockPortraits } from '../helpers/member-portraits';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5418: the tab Work of the Team page. Does the team work, how far are the
 * goals, what comes next and what did the members do; the renewal of the
 * permission with the second factor. The backend is fully mocked.
 *
 * Screenshots of the working and the standing team at 1440x900 and 390x844 in
 * light and dark go to `JOB_RESULTS_DIR/team-work/`.
 */

const RESULTS_DIR = join(process.env.JOB_RESULTS_DIR?.trim() ? resolve(process.env.JOB_RESULTS_DIR) : resolve('test-results'), 'team-work');
const SIZES = [{ width: 1440, height: 900 }, { width: 390, height: 844 }] as const;
/** Sunday, 27 December 2026, 07:30 in Berlin. */
const NOW = new Date('2026-12-27T07:30:00+01:00');
const at = (hours: number) => new Date(NOW.getTime() + hours * 3_600_000).toISOString();
const TEAM = '/api/workspaces/ws-default/team-members';
const PROJECT = { project: 'PROJ-001', projectName: 'Fixture Project' };

type State = 'working' | 'ending' | 'ended';

const people = ['Riley', 'Jordan', 'Casey', 'Quinn', 'Mara', 'Sam', 'Noa', 'Iris'];
const id = (name: string) => `prs_${name.toLowerCase()}`;
const person = (name: string) => ({ name, member: id(name) });
const ROLE = { id: 'reliability-engineer', title: 'Reliability engineer', aspect: 'operations', charter: '', revision: '1', cadence: { report: 'P7D' },
  attributes: {}, budget: { tokensPerWeek: 500_000 }, triggers: [], kpis: [], scope: { areas: [] } };
const instance = (name: string, portraitUrl: string) => ({
  teamMemberId: 'reliability-engineer', instanceId: id(name), roleId: 'reliability-engineer', name, displayName: name, handle: `@${name.toLowerCase()}`,
  state: 'active', place: { kind: 'workspace', id: 'ws-default' }, activationRevision: 1, descriptorRevision: '1', attributes: {}, settings: {},
  allowance: { tokensPerWeek: 500_000 }, history: [], descriptor: ROLE, presentation: { portraitUrl },
});
const target = (kind: string, title: string, key: string, document?: string) =>
  ({ kind, title, project: PROJECT.project, key, ...(document ? { id: document } : {}) });
const goals = [
  { ...PROJECT, key: 'FIX-G1', title: 'The websites run on the new server', kind: 'goal', state: 'running', steps: 4, stepsDone: 2,
    next: 'Casey checks the review host sign-in', since: at(-50), lead: person('Jordan'), contributors: [person('Casey'), person('Riley')], due: '2027-01-10',
    stepList: [{ title: 'The server is ready', due: '2026-12-12', state: 'reached' }, { title: 'The sign-in works', due: '2026-12-20', state: 'reached' },
      { title: 'The review host moves', due: '2026-12-30', state: 'planned' }, { title: 'The websites move', due: '2027-01-10', state: 'planned' }],
    lastReport: { at: at(-23.5), by: 'Jordan', text: 'The new server answers for all three test websites. The review host still needs its sign-in before it can move.' } },
  { ...PROJECT, key: 'FIX-G2', title: 'A new version every day', kind: 'goal', state: 'waiting-for-owner', steps: 3, stepsDone: 1,
    next: 'The check takes 20 minutes', waitsFor: 'May the check run on two hosts?', since: at(-20), lead: person('Quinn'), contributors: [], due: '2027-01-31',
    stepList: [{ title: 'The checks run at night', due: '2026-12-10', state: 'reached' }, { title: 'The check takes 20 minutes', due: '2026-12-24', state: 'overdue' },
      { title: 'A version ships every day', due: '2027-01-31', state: 'planned' }],
    lastReport: { at: at(-3), by: 'Quinn', text: 'The check takes 34 minutes. A second host would bring it below 20 minutes.' } },
  { ...PROJECT, key: 'FIX-G3', title: 'The Studio stays fast', kind: 'limit', state: 'healthy', check: 'Time to open the board', threshold: '2 seconds', trend: 'steady' },
];
const activity = [
  { at: at(-1), member: id('Quinn'), text: 'A second host would bring the check below 20 minutes.', target: target('goal', 'A new version every day', 'FIX-G2'), result: 'waits-for-you' },
  { at: at(-3), member: id('Mara'), text: 'Could not finish the regular look.', result: 'failed', reason: 'The session took too long.', nextTryAt: at(1.5) },
  { at: at(-23.5), member: id('Casey'), text: 'The restore test took 48 minutes.', target: target('card', 'Move the backups to the new disk', 'FIX-9'), result: 'accepted' },
  { at: at(-26), member: id('Iris'), text: 'The Team page follows the design rules.', target: target('document', 'The Team page', 'FIX-W4', 'team-page'), result: 'nothing-to-do' },
];
const next = [
  { member: id('Riley'), at: at(-0.1), running: true, kind: 'goal-check', target: 'The websites run on the new server' },
  { member: id('Jordan'), at: at(0.5), running: false, kind: 'goal-check', target: 'The websites run on the new server' },
  { member: id('Mara'), at: at(1.5), running: false, kind: 'second-try', target: 'Fixture Project' },
  { member: id('Iris'), at: at(24.5), running: false, kind: 'weekly-look', target: 'Fixture Project' },
  { member: id('Quinn'), at: at(48.5), running: false, kind: 'asked' },
];

interface Backend { state: State; canRenew: boolean; empty: boolean; fail: boolean; hold: boolean; verified: boolean; renewals: number; reads: string[];
  portraits: Readonly<Record<string, string>> }

function work(backend: Backend) {
  const stands = backend.state === 'ended';
  const ends = stands ? '2026-12-23T08:00:00Z' : backend.state === 'ending' ? at(21.4) : at(150);
  return {
    team: { state: stands ? 'standing-still' : 'working', ...(stands ? { since: ends, reason: 'permission-ended' } : {}),
      permission: stands ? 'ended' : backend.state === 'ending' ? 'ending' : 'valid', permissionEndsAt: ends,
      canRenew: backend.canRenew, members: 8, workingMembers: stands ? 0 : 8 },
    goals: backend.empty ? goals.slice(2) : goals,
    members: people.map(name => ({ id: id(name), name, role: 'Reliability engineer', department: 'operations', state: stands ? 'permission-ended' : 'working' })),
    activity: backend.empty ? [] : activity, today: backend.empty ? 0 : 12, proposalsOpen: backend.empty ? 0 : 3,
    week: { used: 1_040_000, limit: 4_000_000 }, next: backend.empty || stands ? [] : next,
  };
}

async function open(page: Page, values: Partial<Backend> = {}): Promise<Backend> {
  const backend: Backend = { state: 'working', canRenew: true, empty: false, fail: false, hold: false, verified: false, renewals: 0, reads: [], portraits: {}, ...values };
  const json = (route: Route, body: unknown, status = 200) => route.fulfill({ status, json: body });
  await page.clock.setFixedTime(NOW);
  await page.route(url => url.pathname.startsWith('/api/'), route => json(route, []));
  // A connected hub: without one the app blocks every write after a few seconds.
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'team-mock', connectionToken: 'team-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    let keepAlive: ReturnType<typeof setInterval> | undefined;
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) {
        socket.send('{}\u001e');
        keepAlive ??= setInterval(() => socket.send('{"type":6}\u001e'), 5000);
      }
    });
    socket.onClose(() => clearInterval(keepAlive));
  });
  await page.route('**/api/**/runner/status', route => json(route, { projects: {} }));
  await stubMockedStudioSession(page, { workspaces: true });
  await page.route(url => url.pathname.startsWith(TEAM), async route => {
    const url = new URL(route.request().url());
    const path = url.pathname.slice(TEAM.length);
    if (path === '/brief') {
      backend.reads.push(url.search);
      while (backend.hold) await new Promise(done => setTimeout(done, 50));
      return backend.fail ? json(route, {}, 500) : json(route, work(backend));
    }
    if (path === '/renew-grants') {
      if (!backend.verified) return json(route, { error: 'step-up-required' }, 403);
      backend.renewals++;
      backend.state = 'working';
      return json(route, { grants: people.map(name => ({ principalId: id(name), expiresAt: at(168) })), skipped: [] });
    }
    if (path === '') return json(route, { workspaceId: 'ws-default', modelCategories: [],
      teamMembers: Object.keys(backend.portraits).length ? [{ ...ROLE, source: 'catalogue', descriptor: ROLE, activation: null }] : [],
      instances: Object.entries(backend.portraits).map(([name, portraitUrl]) => instance(name, portraitUrl)) });
    return json(route, path === '/budget' ? { poolTokens: 4_000_000, usedTokens: 1_040_000, teamMembers: {} } : []);
  });
  await page.route(url => url.pathname.endsWith('/auth/step-up'), route => { backend.verified = true; return route.fulfill({ status: 204 }); });
  await page.goto('/#/workspace/team', { waitUntil: 'domcontentloaded', timeout: 60_000 });
  return backend;
}

async function capture(page: Page, name: string, width: number): Promise<void> {
  mkdirSync(RESULTS_DIR, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    // Colours fade into the new theme; capture the settled ones.
    await page.waitForTimeout(400);
    await page.screenshot({ path: join(RESULTS_DIR, `${name}-${width}-${theme}.png`) });
    if (width === 390) {
      // The page scrolls inside the shell; a tall window shows all of it.
      await page.setViewportSize({ width, height: 2300 });
      await page.screenshot({ path: join(RESULTS_DIR, `${name}-${width}-full-${theme}.png`) });
      await page.setViewportSize({ width, height: 844 });
    }
  }
}

test.use({ timezoneId: 'Europe/Berlin' });
test.setTimeout(120_000);

for (const size of SIZES) {
  test.describe(`${size.width}x${size.height}`, () => {
    test.use({ viewport: size });

    test('a working team answers the four questions without a click', async ({ page }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      const backend = await open(page);
      await expect(page.getByTestId('work-state-label')).toHaveText('Working', { timeout: 60_000 });
      expect(backend.reads.every(search => search === '?view=work')).toBe(true);
      await expect(page.getByTestId('work-sentence')).toHaveText('8 members work on 2 goals. Riley is working now, Jordan starts at 08:00.');
      await expect(page.getByTestId('work-today')).toContainText('sessions today');
      await expect(page.getByTestId('work-today')).toContainText('12');
      await expect(page.getByTestId('work-proposals')).toContainText('proposals for you');
      await expect(page.getByTestId('work-proposals').getByRole('link')).toHaveAttribute('href', '#/decisions');
      await expect(page.getByTestId('work-week')).toContainText('26 %');

      const first = page.getByTestId('work-goal').first();
      await expect(page.getByTestId('work-goal')).toHaveCount(2);
      await expect(first.getByTestId('work-goal-state')).toHaveText('On track');
      await expect(first).toContainText('Jordan leads · Casey and Riley help · due 10 January', { useInnerText: true });
      await expect(first).not.toContainText('2027');
      await expect(first).toContainText('Jordan, yesterday 08:00 · Next: Casey checks the review host sign-in');
      await expect(first.locator('[data-step]')).toHaveCount(4);
      expect(await first.locator('[data-step]').evaluateAll(steps => steps.map(step => step.getAttribute('data-step')))).toEqual(['done', 'done', 'current', 'later']);
      await expect(first.getByRole('link')).toHaveAttribute('href', /#\/goals\/.+\/FIX-G1$/);
      await expect(page.getByTestId('work-goal-state').nth(1)).toHaveText('Waits for you');

      const coming = page.getByTestId('work-next-row');
      await expect(coming.nth(0)).toContainText('Now');
      await expect(coming.nth(1)).toContainText('08:00');
      await expect(coming.nth(1)).toContainText('Checks the goal “The websites run on the new server”');
      await expect(coming.nth(3)).toContainText('Mon');
      await expect(coming.nth(3)).toContainText('Weekly look at Fixture Project, 08:00');

      const blocks = await Promise.all(['Goals', 'What the team did', 'Now and next'].map(name => page.getByRole('heading', { name, exact: true }).boundingBox()));
      if (size.width === 390) expect(blocks[1]!.y).toBeLessThan(blocks[2]!.y);
      else expect(blocks[2]!.x).toBeGreaterThan(blocks[0]!.x + 700);
      await expectNoHorizontalOverflow(page, 'working team');
      await capture(page, 'working', size.width);
      expect(errors).toEqual([]);
    });

    test('a member shows the picture of the team file, and the first letter without one', async ({ page }) => {
      const backend = await open(page);
      const portraits = await mockPortraits(page, 'ws-default');
      await expect(page.getByTestId('work-goal').first().locator('.avatar')).toHaveText('J', { timeout: 60_000 });
      await expect(page.getByTestId('member-picture')).toHaveCount(0);
      Object.assign(backend, { portraits: { Jordan: portraits.first, Quinn: portraits.second, Mara: portraits.missing } });
      await page.reload({ waitUntil: 'domcontentloaded' });
      await expect(page.getByTestId('work-goal').first().getByTestId('member-picture')).toHaveAttribute('src', portraits.first, { timeout: 60_000 });
      await expect(page.getByTestId('work-goal').nth(1).getByTestId('member-picture')).toHaveAttribute('src', portraits.second);
      await expect(page.getByTestId('work-activity-row').first().getByTestId('member-picture')).toHaveAttribute('src', portraits.second);
      await expect(page.getByTestId('work-activity-row').nth(1).locator('.avatar'), 'a picture that does not load').toHaveText('M');
      await expect(page.getByTestId('work-next-row').nth(1).getByTestId('member-picture')).toHaveAttribute('src', portraits.first);
      await expect(page.getByTestId('work-next-row').first().locator('.avatar')).toHaveText('R');
      await expectNoHorizontalOverflow(page, 'team with pictures');
      await capture(page, 'look', size.width);
    });

    test('the filters show proposals and problems, and a failed session says why and when it tries again', async ({ page }) => {
      await open(page);
      const rows = page.getByTestId('work-activity-row');
      await expect(rows).toHaveCount(4, { timeout: 60_000 });
      await expect(rows.nth(0).getByRole('link').first()).toHaveAttribute('href', /#\/goals\/.+\/FIX-G2$/);
      await expect(rows.nth(2).getByRole('link').first()).toHaveAttribute('href', '#/tasks/FIX-9');
      await expect(rows.nth(3).getByRole('link').first()).toHaveAttribute('href', '#/projects/PROJ-001/workbenches/team-page');
      await expect(rows.nth(3).getByRole('link').nth(1)).toHaveAttribute('href', /#\/workspace\/team\/prs_iris/);
      const result = rows.nth(1).getByTestId('work-activity-result');
      if (size.width === 390) {
        // Time and state share one line below the text.
        const [text, time, state] = await Promise.all([rows.nth(1).locator('.text').boundingBox(), rows.nth(1).locator('time').boundingBox(), result.boundingBox()]);
        expect(time!.y).toBeGreaterThanOrEqual(text!.y + text!.height);
        expect(Math.abs(time!.y + time!.height / 2 - state!.y - state!.height / 2)).toBeLessThan(6);
      }
      await page.getByTestId('work-filter-proposals').click();
      await expect(rows).toHaveCount(2);
      await expect(page.getByTestId('work-activity-result')).toHaveText(['Waits for you', 'Accepted']);
      await page.getByTestId('work-filter-problems').click();
      await expect(rows).toHaveCount(1);
      await expect(result.or(rows.first().getByTestId('work-activity-result'))).toHaveText('Failed');
      await expect(rows.first()).toContainText('Mara · The session took too long. · Next try today 09:00.');
      await page.getByTestId('work-filter-all').click();
      await expect(rows).toHaveCount(4);
      await expectNoHorizontalOverflow(page, 'filters');
    });

    test('a team that stands still is renewed with the second factor', async ({ page }) => {
      const backend = await open(page, { state: 'ended' });
      await expect(page.getByTestId('work-state-label')).toHaveText('Standing still since 23 December', { timeout: 60_000 });
      await expect(page.getByTestId('work-sentence')).toHaveText("The team's permission has ended. No member starts until you renew it.");
      await expect(page.getByTestId('work-today')).toHaveCount(0);
      await expect(page.getByTestId('work-next-empty')).toHaveText('No run is planned.');
      await expectNoHorizontalOverflow(page, 'standing team');
      await capture(page, 'standing', size.width);
      const renew = page.getByTestId('work-renew');
      await expect(renew).toHaveText('Renew for 7 days');
      await renew.click();
      await page.getByTestId('work-factor-code').fill('123456');
      await expectNoHorizontalOverflow(page, 'second factor');
      expect(backend.renewals).toBe(0);
      await page.getByRole('button', { name: 'Verify and renew' }).click();
      await expect(page.getByTestId('work-state-label')).toHaveText('Working');
      await expect(page.getByTestId('work-factor-code')).toHaveCount(0);
      expect(backend.renewals).toBe(1);
    });

    test('a person without the right reads the notice and sees no button', async ({ page }) => {
      await open(page, { state: 'ended', canRenew: false });
      await expect(page.getByTestId('work-sentence')).toHaveText("The team's permission has ended. No member starts until the owner renews it.", { timeout: 60_000 });
      await expect(page.getByTestId('work-renew')).toHaveCount(0);
      await expect(page.getByTestId('work-state').getByRole('button')).toHaveCount(0);
    });

    test('the end of the permission is announced a day before', async ({ page }) => {
      await open(page, { state: 'ending' });
      await expect(page.getByTestId('work-state-label')).toHaveText('Permission ends soon', { timeout: 60_000 });
      await expect(page.getByTestId('work-sentence')).toHaveText("The team's permission ends in 21 hours. After that no member starts until you renew it.");
      await expect(page.getByTestId('work-renew')).toBeVisible();
    });

    test('a team without a goal shows placeholders first and then says what is missing', async ({ page }) => {
      const backend = await open(page, { empty: true, hold: true });
      await expect(page.getByTestId('work-loading')).toBeVisible({ timeout: 60_000 });
      await expect(page.getByRole('heading', { name: 'Now and next' })).toBeVisible();
      await expect(page.getByTestId('work-state')).toHaveCount(0);
      backend.hold = false;
      await expect(page.getByTestId('work-sentence')).toHaveText('8 members have no goal yet. No run is planned.');
      await expect(page.getByTestId('work-goals-empty')).toContainText('There is no goal yet. A goal gives the team its direction.');
      await expect(page.getByRole('link', { name: 'Open goals' })).toHaveAttribute('href', /#\/workspace\/team\/goals/);
      await expect(page.getByTestId('work-activity-empty')).toHaveText('No member has worked yet.');
      await expectNoHorizontalOverflow(page, 'team without a goal');
      await capture(page, 'no-goal', size.width);
    });
  });
}

test('an answer that cannot be read offers another try', async ({ page }) => {
  const backend = await open(page, { fail: true });
  await expect(page.getByTestId('work-failed')).toContainText('The work of the team could not be loaded.', { timeout: 60_000 });
  backend.fail = false;
  await page.getByRole('button', { name: 'Try again' }).click();
  await expect(page.getByTestId('work-state-label')).toHaveText('Working');
  await expect(page.getByTestId('work-failed')).toHaveCount(0);
});

test('Work is the start; People and Manage keep their address', async ({ page }) => {
  await open(page);
  const tabs = page.getByRole('group', { name: 'Team page' }).getByRole('button');
  await expect(tabs).toHaveText(['Work', 'People', 'Manage'], { timeout: 60_000 });
  await expect(tabs.first()).toHaveAttribute('aria-pressed', 'true');
  await tabs.nth(1).click();
  await expect(page).toHaveURL(/#\/workspace\/team\?.*tab=people/);
  await page.reload({ waitUntil: 'domcontentloaded' });
  await expect(tabs.nth(1)).toHaveAttribute('aria-pressed', 'true', { timeout: 60_000 });
  await tabs.first().click();
  await expect(page.getByTestId('work-state')).toBeVisible();
  await expect(page).not.toHaveURL(/tab=/);
});

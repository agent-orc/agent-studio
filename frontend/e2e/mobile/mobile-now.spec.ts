import { quickWishFlow } from '../helpers/quick-wish';
import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'fs';
import * as path from 'path';
import type { NowResponse } from '../../src/app/features/mobile/pages/now/models/now.model';
import { emptyCopy, expectFixedHeadingFits } from '../helpers/mobile-phone';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { CODING_SERVER, NO_BACKUP, STUDIO_SERVER, TEST_SERVER, serversOf } from '../../src/app/features/mobile/testing/server-fixtures';

/**
 * AGT-5398, AGT-5588: Operations `#/m/now` at 390x844. The backend is mocked; the
 * answer of `GET /api/operator/now` is the only thing that differs per test.
 * Screenshots of every state in light and dark go to `JOB_RESULTS_DIR/mobile-now/`.
 */

const RESULTS_DIR = path.join(process.env.JOB_RESULTS_DIR?.trim()
  ? path.resolve(process.env.JOB_RESULTS_DIR)
  : path.resolve('test-results'), 'mobile-now');
/** 10:00 on a Sunday in Berlin. */
const NOW = new Date('2026-12-27T09:00:00Z');

const HEALTHY: NowResponse = {
  at: NOW.toISOString(), timeZone: 'Europe/Berlin',
  health: { state: 'good', problems: [] },
  counts: { running: 3, waiting: 11, inReview: 4, finishedToday: 6 },
  days: [['21', 7], ['22', 10], ['23', 5], ['24', 14], ['25', 0], ['26', 3], ['27', 6]]
    .map(([day, finished]) => ({ date: `2026-12-${day}`, finished: Number(finished) })),
  running: [
    {
      key: 'AGT-5401', title: 'Releases appear under Needs you', project: 'Agent Studio', step: 'coding', minutes: 24,
      summary: 'A release that waits for you shows up in the list of open questions, with one button to approve it.',
      steps: [{ step: 'coding', startedAt: '2026-12-27T08:36:00Z', endedAt: null }],
    },
    {
      key: 'AGT-5380', title: 'Members answer in the chat', project: 'Agent Studio', step: 'review', minutes: 6,
      steps: [
        { step: 'coding', startedAt: '2026-12-27T07:12:00Z', endedAt: '2026-12-27T08:50:00Z' },
        { step: 'review', startedAt: '2026-12-27T08:54:00Z', endedAt: null },
      ],
    },
    {
      key: 'WEB-12', title: 'The price page loads its pictures only when somebody scrolls to them', project: 'Website', step: 'merge', minutes: 1,
      steps: [
        { step: 'coding', startedAt: '2026-12-26T21:00:00Z', endedAt: '2026-12-26T22:10:00Z' },
        { step: 'review', startedAt: '2026-12-27T08:30:00Z', endedAt: '2026-12-27T08:59:00Z' },
        { step: 'merge', startedAt: '2026-12-27T08:59:00Z', endedAt: null },
      ],
    },
  ],
  version: { name: '0.42.0', switchedAt: '2026-12-26T17:20:00Z', healthy: true },
  subscriptions: [
    { provider: 'claude', usedPercent: 10, resetsAt: '2026-12-29T12:00:00Z' },
    { provider: 'codex', usedPercent: 63, resetsAt: '2026-12-31T06:00:00Z' },
  ],
  recoveries: 0,
  unavailable: [],
};
const SURENESS: NowResponse = {
  ...HEALTHY,
  quickChanges: [
    { project: 'Website', target: 'Beta', percent: 90, open: 5, estimate: true, lastFullCheckAt: '2026-12-26T22:10:00Z' },
    { project: 'Agent Studio', target: 'Master', percent: 97, open: 3, estimate: false, lastFullCheckAt: '2026-12-27T08:15:00Z', coveredDays: 23 },
    { project: 'Shop', target: 'Beta', percent: 100, open: 0, estimate: true, lastFullCheckAt: null },
  ],
};
const PROBLEM: NowResponse = {
  ...HEALTHY,
  health: {
    state: 'slow',
    problems: [{ level: 'slow', text: 'New cards wait: the server is busy.', target: '#/workspace/settings/environment' }],
  },
};
const IDLE: NowResponse = { ...HEALTHY, counts: { running: 0, waiting: 0, inReview: 0, finishedToday: 6 }, running: [] };
const PARTIAL: NowResponse = {
  ...HEALTHY, health: { state: 'good', problems: [] }, counts: null, days: null, running: null, version: null, subscriptions: null,
  recoveries: null, unavailable: ['running', 'counts', 'days', 'health', 'version', 'subscriptions', 'recoveries'],
};

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

interface Backend {
  /** The next answer; null answers 503. */
  answer: NowResponse | null;
  reads: number;
  writes: string[];
  errors: string[];
}

async function open(page: Page, answer: NowResponse | null, theme: 'light' | 'dark' = 'light'): Promise<Backend> {
  const backend: Backend = { answer, reads: 0, writes: [], errors: [] };
  page.on('pageerror', error => backend.errors.push(error.stack ?? error.message));
  page.on('request', request => {
    if (request.method() !== 'GET') backend.writes.push(`${request.method()} ${new URL(request.url()).pathname}`);
  });
  await page.clock.install({ time: NOW });
  await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
  await page.route('**/hubs/**', route => route.abort());
  await page.route('**/update/status', route => json(route, { phase: 'idle', isRunning: false, behindBy: 0 }));
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { auth: true });
  await page.route('**/api/crash-recovery/pending', route => json(route, { pending: [] }));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/operator/now', route => {
    backend.reads++;
    return backend.answer ? json(route, backend.answer) : route.fulfill({ status: 503, body: '' });
  });
  await page.route('**/api/operator/servers/brief', route => json(route, serversOf([NO_BACKUP, CODING_SERVER, STUDIO_SERVER, TEST_SERVER])));
  await page.route('**/api/operator/attention/brief', route => json(route, { counts: {}, unread: 0, items: [
    { occurrenceId: 'q1', subjectKind: 'card', subjectKey: 'ALPHA-1', group: 'questions', title: 'Which region?', shortText: '',
      waitingSince: '2026-12-26T09:00:00Z', heldCards: 7 },
  ] }));
  await page.goto('/#/m/now');
  await expect(page.getByTestId('mobile-page-now')).toBeVisible();
  return backend;
}

async function expectFits(page: Page): Promise<void> {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
  expect(overflow, 'the page is not wider than the screen').toBeLessThanOrEqual(0);
}

async function capture(page: Page, name: string): Promise<void> {
  mkdirSync(RESULTS_DIR, { recursive: true });
  // The sheet rises for 0.22 s; capture its resting place.
  await page.evaluate(() => Promise.all(document.getAnimations()
    .filter(animation => animation.effect?.getComputedTiming().iterations !== Infinity)
    .map(animation => animation.finished)));
  await page.screenshot({ path: path.join(RESULTS_DIR, `${name}.png`) });
}

test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

test('a 120-character word fits the now heading at both phone widths', async ({ page }) => {
  await open(page, HEALTHY);
  await expectFixedHeadingFits(page.getByTestId('mobile-page-title'));
});

test('healthy: the technology, then the work, then the days, and the usage behind its button', async ({ page }) => {
  const backend = await open(page, HEALTHY);
  await expect(page.getByTestId('mobile-now-state')).toHaveText('Updated just now.');
  await expect(page.getByTestId('mobile-page-title')).toHaveText('The technology works');
  await expect(page.getByTestId('mobile-now-technology').locator('.m-row')).toHaveText([
    /Websites\s*Not measured/, /Studio\s*Version 0\.42\.0, live since Saturday, 18:20/, /Servers\s*One of four servers needs a look\./,
    /Connection to the providers\s*Claude and Codex answer/,
  ]);
  await expect(page.getByTestId('mobile-now-waiting')).toHaveText(
    'A line is normal. 7 of the 11 cards wait for a decision from you, the others for a free place.');
  const tops = await Promise.all(['technology', 'counts', 'running', 'days'].map(async id => (await page.getByTestId(`mobile-now-${id}`).boundingBox())!.y));
  expect(tops, 'first the technology, then the work, then the days').toEqual([...tops].sort((a, b) => a - b));
  await expect(page.getByTestId('mobile-now-problem')).toHaveCount(0);
  await expect(page.getByTestId('mobile-now-counts').locator('.m-tile')).toHaveText(['3in work', '11in line', '6finished today']);

  const days = page.getByTestId('mobile-now-day');
  await expect(days).toHaveCount(7);
  await expect(days.first()).toHaveAttribute('aria-label', 'Monday: 7 cards finished');
  await expect(days.last()).toHaveAttribute('aria-label', 'Today: 6 cards finished');
  const colours = await days.locator('i').evaluateAll(bars => bars.map(bar => getComputedStyle(bar).backgroundColor));
  expect(new Set(colours.slice(0, 6)).size, 'one colour for past days').toBe(1);
  expect(colours[6], 'the accent for today').not.toBe(colours[0]);
  const shownDay = page.getByTestId('mobile-now-shown-day');
  await expect(shownDay).toHaveText('6 today');
  await days.nth(3).tap();
  await expect(shownDay).toHaveText('14 on Thursday');
  await days.nth(3).tap();
  await expect(shownDay).toHaveText('6 today');

  const rows = page.getByTestId('mobile-now-running').locator('.m-row');
  await expect(rows.locator('p')).toHaveText([
    'Coding for 24 minutes', 'Review for 6 minutes', 'Merge for 1 minute',
  ]);
  expect(await rows.evaluateAll(list => list.map(row => row.querySelectorAll('.m-steps .done').length))).toEqual([1, 2, 3]);
  await expect(page.getByTestId('mobile-now-review')).toHaveText('4 cards are in review.');
  await expect(page.getByTestId('mobile-now-recovery')).toHaveText('Nothing to recover.');
  await expectFits(page);
  const usage = page.getByTestId('mobile-usage');
  await expect(usage).toHaveAccessibleName(
    'Tokens this week: Claude 10 percent, Codex 63 percent, above 100 percent at the end at this pace. Show details');
  await expect(page.getByTestId('mobile-usage-ring')).toHaveCount(2);
  await expect(page.getByTestId('mobile-usage-high')).toHaveCount(1);
  await usage.tap();
  const providers = page.getByTestId('mobile-usage-provider');
  await expect(providers.first()).toContainText(/Claude\s*10 percent used/);
  await expect(providers.first()).toContainText('70 percent of the week is over. At the end: 14 percent at this pace.');
  await expect(providers.first()).toContainText('Starts again on Tuesday, 13:00');
  await expect(providers.nth(1)).toContainText('More than the week allows at this pace');
  await page.goBack();
  await expect(page.getByTestId('mobile-usage-sheet')).toHaveCount(0);
  expect(backend.writes, 'the page only shows').toEqual([]);
  expect(backend.errors).toEqual([]);
});

test('one problem changes the heading and opens the page that helps', async ({ page }) => {
  const backend = await open(page, PROBLEM);
  const problem = page.getByTestId('mobile-now-problem');
  await expect(problem).toHaveText('New cards wait: the server is busy.');
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Something is slow');
  await expect(problem.locator('.status-indicator')).toHaveCSS('font-size', '16px');
  const above = (await problem.boundingBox())!;
  const numbers = (await page.getByTestId('mobile-now-counts').boundingBox())!;
  expect(above.y + above.height).toBeLessThanOrEqual(numbers.y);
  expect(above.height, 'a 48 px touch target').toBeGreaterThanOrEqual(48);
  await expectFits(page);
  expect(backend.errors).toEqual([]);
  await problem.tap();
  await expect(page).toHaveURL(/#\/workspace\/settings\/environment/);
  await expect(page.getByTestId('mobile-root')).toHaveCount(0);
  await expect(page.getByTestId('app-shell')).toBeVisible();
});

test('nothing running, and parts that are not available', async ({ page }) => {
  const backend = await open(page, IDLE);
  await expect(page.getByTestId('mobile-now-idle')).toHaveText('Nothing runs right now.');
  backend.answer = PARTIAL;
  await page.clock.runFor(20_000);
  await expect(page.getByTestId('mobile-now-idle')).toHaveText('Running work is not available right now.');
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Some checks do not answer');
  await expect(page.getByTestId('mobile-now-counts').locator('b')).toHaveText(['–', '–', '–']);
  await expect(page.getByTestId('mobile-now-day')).toHaveCount(0);
  await expect(page.getByTestId('mobile-now-review')).toHaveText('Not available right now.');
  await expect(page.getByTestId('mobile-now-recovery')).toHaveText('Not available right now.');
  backend.answer = { ...HEALTHY, recoveries: 2 };
  await page.clock.runFor(20_000);
  await expect(page.getByTestId('mobile-now-recovery')).toContainText('2 unsaved changes found after a restart.');
  // A person without access to the installation gets no number, and that is no failure.
  backend.answer = { ...HEALTHY, recoveries: null };
  await page.clock.runFor(20_000);
  await expect(page.getByTestId('mobile-now-review')).toBeVisible();
  await expect(page.getByTestId('mobile-now-recovery')).toHaveCount(0);
  expect(backend.errors).toEqual([]);
});

test('refreshes every 20 seconds and says how old the data is when that fails', async ({ page }) => {
  const backend = await open(page, HEALTHY);
  await expect(page.getByTestId('mobile-now-state')).toContainText('Updated just now.');
  expect(backend.reads).toBe(1);
  backend.answer = null;
  for (let read = 2; read <= 11; read++) {
    await page.clock.runFor(20_000);
    await expect.poll(() => backend.reads).toBe(read);
  }
  await expect(page.getByTestId('mobile-now-state')).toHaveText(/Could not refresh\.\s*This is from 3 minutes ago\./);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('The technology worked at the last check');
  await expect(page.getByTestId('mobile-now-counts')).toContainText('11');
  backend.answer = HEALTHY;
  await page.clock.runFor(20_000);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('The technology works');
  expect(backend.errors).toEqual([]);
});

test('a first read that fails offers to try again', async ({ page }) => {
  const backend = await open(page, null);
  await expect(page.getByTestId('mobile-state-error')).toBeVisible();
  backend.answer = HEALTHY;
  await page.getByTestId('mobile-state-retry').tap();
  await expect(page.getByTestId('mobile-now-counts')).toBeVisible();
});

test('a tap on running work opens its sheet, Back closes it, and the link opens the card', async ({ page }) => {
  const backend = await open(page, HEALTHY);
  await page.getByTestId('mobile-now-running').locator('.m-row').nth(1).tap({ position: { x: 40, y: 72 } });
  const sheet = page.getByTestId('mobile-now-sheet');
  await expect(sheet).toContainText('Members answer in the chat');
  await expect(sheet).toContainText('AGT-5380');
  await expect(page.getByTestId('mobile-now-steps').locator('.m-row')).toHaveText([
    /Coding\s*08:12 to 09:50/, /Review\s*Runs since 09:54/, /Merge\s*Comes next/,
  ]);
  await page.goBack();
  await expect(sheet).toHaveCount(0);
  await expect(page).toHaveURL(/#\/m\/now$/);

  await page.getByTestId('mobile-now-card').first().tap();
  await expect(page.getByTestId('mobile-now-summary')).toContainText('A release that waits for you');
  // The card stays readable when it leaves the list during a refresh.
  backend.answer = IDLE;
  await page.clock.runFor(20_000);
  await expect(page.getByTestId('mobile-now-idle')).toBeAttached();
  await expect(sheet).toContainText('Releases appear under Needs you');
  expect(backend.errors).toEqual([]);
  await page.getByTestId('mobile-now-open-card').tap();
  await expect(page).toHaveURL(/#\/tasks\/AGT-5401/);
  await expect(page.getByTestId('mobile-root')).toHaveCount(0);
  await expect(page.getByTestId('app-shell')).toBeVisible();
});

for (const theme of ['light', 'dark'] as const) {
  test(`screenshots of every state in ${theme}`, async ({ page }) => {
    const backend = await open(page, HEALTHY, theme);
    const scroller = page.getByTestId('mobile-scroll');
    const next = async (answer: NowResponse | null, minutes = 0) => {
      backend.answer = answer;
      await page.clock.runFor(20_000 + minutes * 60_000);
    };
    await expect(page.getByTestId('mobile-now-counts')).toBeVisible();
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
    await capture(page, `healthy--${theme}`);
    await scroller.evaluate(element => element.scrollTo(0, element.scrollHeight));
    await capture(page, `healthy-end--${theme}`);
    await scroller.evaluate(element => element.scrollTo(0, 0));
    await page.getByTestId('mobile-now-day').nth(3).tap();
    await capture(page, `day-chosen--${theme}`);
    await page.getByTestId('mobile-now-day').nth(3).tap();
    await page.getByTestId('mobile-usage').tap();
    await expect(page.getByTestId('mobile-usage-sheet')).toBeVisible();
    await capture(page, `usage--${theme}`);
    await page.goBack();
    await page.getByTestId('mobile-now-card').first().tap();
    await expect(page.getByTestId('mobile-now-sheet')).toBeVisible();
    await capture(page, `sheet--${theme}`);
    await page.goBack();
    await expect(page.getByTestId('mobile-now-sheet')).toHaveCount(0);
    await next(PROBLEM);
    await expect(page.getByTestId('mobile-now-problem')).toBeVisible();
    await capture(page, `problem--${theme}`);
    await next({
      ...PROBLEM, version: { ...HEALTHY.version!, healthy: false },
      health: { state: 'broken', problems: [
        { level: 'broken', text: 'An app of Website is not reachable.', target: '#/decisions' }, ...PROBLEM.health!.problems,
        { level: 'slow', text: 'Finished work waits: its tests do not move on.', target: '#/decisions' },
      ] },
    });
    await expect(page.getByTestId('mobile-now-problem')).toHaveCount(3);
    await capture(page, `three-problems--${theme}`);
    await next(IDLE);
    await expect(page.getByTestId('mobile-now-idle')).toBeVisible();
    await capture(page, `nothing-running--${theme}`);
    await next(PARTIAL);
    await expect(page.getByTestId('mobile-page-title')).toContainText('Some checks');
    await capture(page, `parts-missing--${theme}`);
    await next(HEALTHY);
    await expect(page.getByTestId('mobile-page-title')).toHaveText('The technology works');
    await next(null, 3);
    await expect(page.getByTestId('mobile-now-state')).toContainText('Could not refresh.');
    await capture(page, `refresh-failed--${theme}`);
    await emptyCopy(page);
    await page.reload();
    await expect(page.getByTestId('mobile-state-error')).toBeVisible();
    await capture(page, `first-read-failed--${theme}`);
    expect(backend.errors).toEqual([]);
  });
}

quickWishFlow(390, async (page, theme, install) => {
  await open(page, HEALTHY, theme);
  await install();
  await expect(page.getByTestId('mobile-now-state')).toBeVisible();
});

test('says how sure the live versions with quick changes are (AGT-5585)', async ({ page }) => {
  const backend = await open(page, HEALTHY);
  const section = page.getByTestId('mobile-now-quick-changes');
  await expect(page.getByTestId('mobile-now-counts')).toBeVisible();
  await expect(section, 'an answer without the figure').toHaveCount(0);
  backend.answer = SURENESS;
  await page.clock.runFor(20_000);
  await expect(section.locator('.m-row')).toHaveText([
    /Website, Beta\s*90 % sure, estimate\s*5 open changes\. Last full check on Saturday, 23:10\./,
    /Agent Studio, Master\s*97 % sure, test runs of 23 days\s*3 open changes\. Last full check today at 09:15\./,
    /Shop, Beta\s*100 % sure, estimate\s*No open change\. No full check yet\./,
  ]);
  await expectFits(page);
  backend.answer = { ...HEALTHY, quickChanges: null, unavailable: ['quickChanges'] };
  await page.clock.runFor(20_000);
  await expect(section).toHaveText('Not available right now.');
  await expect(page.getByTestId('mobile-page-title')).toHaveText('The technology works');
  expect(backend.errors).toEqual([]);
});

for (const theme of ['light', 'dark'] as const) {
  test(`screenshots of the figure in ${theme} at both widths`, async ({ page }) => {
    await open(page, SURENESS, theme);
    const directory = path.join(RESULTS_DIR, '..', 'phone-now');
    mkdirSync(directory, { recursive: true });
    for (const [width, height] of [[1440, 1300], [390, 1700]]) {
      await page.setViewportSize({ width, height });
      await expect(page.getByTestId('mobile-now-quick-changes')).toBeVisible();
      await expectFits(page);
      await page.screenshot({ path: path.join(directory, `after-${width}-${theme}.png`) });
    }
  });
}

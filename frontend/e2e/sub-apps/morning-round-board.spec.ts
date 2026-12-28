import { expect, test, type Page } from '@playwright/test';
import type { Chart, RoundWidget } from '../../src/app/features/report-widgets/models/round-widget';
import { CHARTS, notMeasured, widgetOf } from '../../src/app/features/report-widgets/testing/round-widgets.fixture';
import { FULL_STUDIO_KEY, PHONES, expectNoHorizontalOverflow, json, load, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { MANIFEST, TEAM, expectTouchTargets, mockRound, openRound, unlisted, type Traffic } from '../helpers/morning-round';

/**
 * AGT-5609: the round of the day as six tiles with "Run again", at the top of
 * a project's overview and on the start page of the sub-app. The backend is
 * mocked and the clock stands on Monday, 28 December 2026, 09:10. Screenshots
 * at 1440 and 390 px in light and dark go to `JOB_RESULTS_DIR/morning-round-board/`.
 * Playing the round is tested with the player (AGT-5607).
 */

const OVERVIEW = '/#/projects/fixture-project/overview';
const TODAY = '2026-12-28';
const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const store = phoneCapture('morning-round-board');
const FORMS: readonly Chart['form'][] = ['deadlines', 'columns', 'meter', 'runs', 'bars', 'line'];
const TITLES = [
  'Two questions wait, and one of them holds the next release.', 'Nine deploys in seven days, one failed.',
  'The demo server stopped after the update.', 'Two new bugs since Thursday, both in the sign-in.',
  'Cards waited seven hours for their review.', 'The week will end below its limit.',
];

type Member = { roleId: string; instanceId: string | null; state: string; reason?: string; text?: object };
type RunState = 'waiting' | 'running' | 'written' | 'failed';

function written(index: number, change: object = {}): Member {
  return {
    roleId: TEAM[index].role, instanceId: `TMI-${index + 1}`, state: 'written',
    text: {
      writtenAtUtc: `2026-12-28T06:${18 + index}:00Z`, say: 'The spoken sentence.', mark: 'proven', details: [], sources: [], questions: [], decisionNotes: [], facts: [],
      report: { title: TITLES[index], parts: { happened: 'What happened.', reason: 'Why.', next: 'What comes next.', unknown: 'What is not known.' } }, ...change,
    },
  };
}

const widgets: readonly RoundWidget[] = FORMS.map(form => widgetOf(CHARTS[form]));
const board = { date: TODAY, members: TEAM.map((member, index) => ({
  roleId: member.role, instanceId: `TMI-${index + 1}`, key: [], comparison: { columns: ['Today', 'Yesterday', 'Last week'], rows: [] },
  widgets: [notMeasured(CHARTS.parts, 'other'), widgets[index]], overview: FORMS[index], report: [],
})) };
const settings = { enabled: true, days: 'working', start: '07:00', tokenLimit: 300_000, tokensUsedToday: 180_000, nextRunUtc: '2026-12-29T06:00:00Z' };

function run(states: readonly RunState[], finishedAtUtc: string | null = null) {
  return {
    id: 'RUN-2', startedAtUtc: '2026-12-28T08:10:00Z', finishedAtUtc, startedBy: { kind: 'person', name: 'Owner' }, tokens: 0,
    members: states.map((state, index) => ({ instanceId: `TMI-${index + 1}`, roleId: TEAM[index].role, state, startedAtUtc: null, finishedAtUtc: null, tokens: 0, skills: [] })),
  };
}

interface Server {
  day: { date: string | null; members: Member[] };
  runs: object[];
  plans: Record<string, { status: number; body: object }>;
  start: { status: number; body: object };
  started: object[];
}

async function mockBoard(page: Page, change: Partial<Server> = {}): Promise<Server> {
  const server: Server = {
    day: { date: TODAY, members: TEAM.map((_, index) => written(index)) }, runs: [],
    plans: {
      changed: { status: 200, body: { instanceIds: ['TMI-5', 'TMI-6'], estimatedTokens: 28_000, tokensLeft: 120_000 } },
      all: { status: 200, body: { instanceIds: TEAM.map((_, index) => `TMI-${index + 1}`), estimatedTokens: 144_000, tokensLeft: 120_000 } },
    },
    start: { status: 202, body: { runId: 'RUN-2' } }, started: [], ...change,
  };
  const root = '**/api/projects/Fixture%20Project/morning-round';
  await page.route(root, route => json(route, { projectId: 'PROJ-001', ...server.day }));
  await page.route(`${root}/board`, route => json(route, board));
  await page.route(`${root}/settings`, route => json(route, settings));
  await page.route(`${root}/runs?**`, route => json(route, server.runs));
  await page.route(`${root}/runs`, route => {
    server.started.push(route.request().postDataJSON());
    if (server.start.status === 202) server.runs = [run(['waiting', 'waiting', 'waiting', 'waiting', 'running', 'waiting'])];
    return route.fulfill({ status: server.start.status, contentType: 'application/json', body: JSON.stringify(server.start.body) });
  });
  await page.route(`${root}/runs/plan`, route => {
    const plan = server.plans[route.request().postDataJSON().scope];
    return route.fulfill({ status: plan.status, contentType: 'application/json', body: JSON.stringify(plan.body) });
  });
  return server;
}

/** The other blocks of the overview: three with figures, the rest not available. */
async function mockOverview(page: Page): Promise<void> {
  await page.route(/\/api\/(projects\/[^/]+\/(deployment\/summary|snapshot|visual-evidence|token-usage\/reviews|wiki\/pulse)|git\/inventory)/, route => route.fulfill({ status: 500, body: '' }));
  await page.route('**/api/projects/*/token-usage/summary', route => json(route, { project: 'Fixture Project', hasData: true, last24hTotalTokens: 124_000, last7dTotalTokens: 831_000 }));
  await page.route('**/api/projects/*/throughput', route => json(route, { project: 'Fixture Project', gateSlots: { busy: 2, total: 3 }, recentCompletions: [] }));
}

const tile = (page: Page, index: number) => page.getByTestId(`round-tile-${TEAM[index].role}`);
const roundRequests = (traffic: Traffic) => traffic.sent.filter(request => request.path.includes('/morning-round'));

async function openOverview(page: Page): Promise<void> {
  await page.goto(OVERVIEW);
  await expect(page.getByTestId('project-overview-dashboard')).toBeVisible({ timeout: 30_000 });
}

/** All tiles in one picture: the page scrolls inside its frame. */
async function capture(page: Page, name: string, height = 900): Promise<void> {
  const { width } = page.viewportSize()!;
  await page.setViewportSize({ width, height });
  await page.evaluate(() => Promise.all([...document.images].map(image => image.decode().catch(() => undefined))));
  await store(page, name);
}

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

test.describe('the tiles of the round', () => {
  test.use(DESKTOP);

  test('six tiles with a sentence, a number, a chart and the way to the report', async ({ page }) => {
    const traffic = await mockRound(page);
    await mockBoard(page);
    await page.route('**/api/operator/attention/brief', route => json(route, { counts: { questions: 1, accept: 0, stuck: 0 }, unread: 0, items: [
      { occurrenceId: 'card:FIX-20', subjectKind: 'card', subjectKey: 'FIX-20', cardKey: 'FIX-20', group: 'questions', project: 'PROJ-001',
        title: 'Which address does the demo get?', waitingSince: '2026-12-26T07:00:00Z', dueAt: '2026-12-28T00:00:00Z' },
    ] }));
    await openRound(page);
    await expect(page.locator('article[data-testid^="round-tile-"]')).toHaveCount(6);
    await expect(page.getByTestId('round-board-times')).toHaveText('Today 07:23 · next Tuesday 07:00');
    await expect(page.getByTestId('round-board-setup')).toHaveAttribute('href', /#\/apps\/morning-round\/fixture-project\/setup$/);
    for (const [index, member] of TEAM.entries()) {
      await expect(tile(page, index).getByRole('heading')).toContainText(member.name);
      await expect(tile(page, index).getByTestId('round-tile-headline')).toHaveText(TITLES[index]);
      await expect(tile(page, index).getByTestId('round-tile-figure')).toContainText(widgets[index].headline.value);
      await expect(tile(page, index).getByTestId('round-tile-report')).toHaveAttribute('href', new RegExp(`#/apps/morning-round/fixture-project/${member.role}$`));
    }
    await expect(page.getByTestId('round-tile-deadline')).toHaveText('Answer today');
    await expect(tile(page, 0).getByTestId('round-tile-deadline')).toBeVisible();
    for (const [width, columns] of [[1440, 3], [1179, 2], [390, 1]]) {
      await page.setViewportSize({ width, height: 900 });
      const lefts = await page.locator('article[data-testid^="round-tile-"]').evaluateAll(rows => rows.map(row => Math.round(row.getBoundingClientRect().left)));
      expect(new Set(lefts).size, `tiles in a row at ${width} px`).toBe(columns);
    }
    expect(unlisted(traffic, MANIFEST.reads)).toEqual([]);
    expect(traffic.errors).toEqual([]);
  });

  test('a member who writes, one who failed, a role nobody holds and an old sentence', async ({ page }) => {
    await mockRound(page);
    await mockBoard(page, { day: { date: TODAY, members: [
      written(0, { report: null, say: '{f:open} questions wait.', facts: [{ id: 'open', value: 'Two', form: 'text' }] }),
      { roleId: TEAM[1].role, instanceId: 'TMI-2', state: 'running' },
      { roleId: TEAM[2].role, instanceId: 'TMI-3', state: 'failed', reason: 'The session ended before the text was complete.' },
      { roleId: TEAM[3].role, instanceId: null, state: 'not-staffed' },
    ] } });
    await openRound(page);
    await expect(tile(page, 0).getByTestId('round-tile-headline')).toHaveText('Two questions wait.');
    await expect(tile(page, 1).getByTestId('round-tile-writing')).toHaveText('Casey is writing');
    await expect(tile(page, 2).getByTestId('round-tile-line')).toHaveText('No report today: The session ended before the text was complete');
    await expect(tile(page, 3).getByTestId('round-tile-line')).toHaveText('Not staffed');
    await expect(tile(page, 4).getByTestId('round-tile-line')).toHaveText('Report of Tuesday');
    for (const index of [2, 3, 4]) await expect(tile(page, index).getByTestId('round-tile-figure')).toContainText(widgets[index].headline.value);
    await capture(page, 'states-1440--light');
  });

  test('no round yet, and the round of an earlier day', async ({ page }) => {
    await mockRound(page);
    const server = await mockBoard(page, { day: { date: null, members: [] } });
    await openRound(page);
    await expect(page.getByTestId('round-board-times')).toHaveText('No round yet · next Tuesday 07:00');
    await expect(tile(page, 0).getByTestId('round-tile-headline')).toHaveText(TEAM[0].says);
    server.day = { date: '2026-12-25', members: [written(0, { writtenAtUtc: '2026-12-25T06:12:00Z' })] };
    await page.reload();
    await expect(page.getByTestId('round-board-times')).toHaveText('Friday 07:12 · next Tuesday 07:00');
    await expect(tile(page, 0).getByTestId('round-tile-headline')).toHaveText(TITLES[0]);
    await expect(tile(page, 0).getByTestId('round-tile-line')).toHaveText('Report of Friday');
  });
});

test.describe('"Run again"', () => {
  test.use(DESKTOP);

  test('"Only new figures" names who writes, and the tiles follow the run', async ({ page }) => {
    const traffic = await mockRound(page);
    const server = await mockBoard(page);
    await openRound(page);
    await page.getByTestId('round-run').click();
    const changed = page.getByTestId('round-run-changed');
    await expect(changed).toContainText('Their figures changed since the last report: Riley (Review), Quinn (Cost controller).');
    await expect(changed).toContainText('28k tokens. 120k of 300k are left today.');
    expect(server.started).toEqual([]);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('round-run-menu')).toHaveCount(0);
    await expect(page.getByTestId('round-run')).toBeFocused();
    await page.getByTestId('round-run').click();
    await expect(page.getByTestId('round-run-menu')).toBeVisible();
    await page.getByRole('heading', { name: 'Morning round' }).last().click();
    await expect(page.getByTestId('round-run-menu')).toHaveCount(0);

    await page.getByTestId('round-run').click();
    await changed.click();
    await expect(page.getByTestId('round-run')).toHaveText('Running');
    expect(server.started).toEqual([{ scope: 'changed' }]);
    await expect(page.getByTestId('round-board-times')).toHaveText('Writing, 0 of 6 done');
    await expect(tile(page, 4).getByTestId('round-tile-writing')).toHaveText('Riley is writing');
    await expect(tile(page, 5).getByTestId('round-tile-writing')).toHaveText('Waits');
    await capture(page, 'running-1440--light');

    server.day.members[4] = written(4, { report: { title: 'The new report of Riley.' }, writtenAtUtc: '2026-12-28T08:10:00Z' });
    server.runs = [run(Array<RunState>(6).fill('written'), '2026-12-28T08:12:00Z')];
    await expect(page.getByTestId('round-run')).toHaveText('Run again', { timeout: 10_000 });
    await expect(tile(page, 4).getByTestId('round-tile-headline')).toHaveText('The new report of Riley.');
    await expect(page.getByTestId('round-board-times')).toHaveText('Today 09:10 · next Tuesday 07:00');
    expect(unlisted(traffic, [...MANIFEST.reads, ...MANIFEST.actions])).toEqual([]);
    expect(traffic.errors).toEqual([]);
  });

  test('"All six" above the limit says so, and the click allows it once', async ({ page }) => {
    await mockRound(page);
    const server = await mockBoard(page);
    server.plans.changed = { status: 409, body: { errorCode: 'nothing-to-run', error: 'Nothing changed.' } };
    await openRound(page);
    await page.getByTestId('round-run').click();
    await expect(page.getByTestId('round-run-none-changed')).toHaveText('No figures changed since the last reports.');
    await expect(page.getByTestId('round-run-all')).toContainText("144k tokens. That is 24k above today's limit. Your click allows it once.");
    await capture(page, 'over-limit-1440--light');
    await page.getByTestId('round-run-all').click();
    await expect(page.getByTestId('round-run')).toHaveText('Running');
    expect(server.started).toEqual([{ scope: 'all', allowOverLimit: true }]);
  });

  test('a limit reached meanwhile asks again, and a refusal stands beside the button', async ({ page }) => {
    await mockRound(page);
    const server = await mockBoard(page, { start: { status: 409, body: { errorCode: 'over-limit', estimatedTokens: 28_000, tokensLeft: 8_000 } } });
    await openRound(page);
    await page.getByTestId('round-run').click();
    await page.getByTestId('round-run-changed').click();
    await expect(page.getByTestId('round-run-changed')).toContainText("That is 20k above today's limit.");
    await expect(page.getByTestId('round-run-changed')).toContainText('Riley (Review)');
    server.start = { status: 503, body: { errorCode: 'studio-starting', error: 'Studio is still starting. Try again in a minute.' } };
    await page.getByTestId('round-run-changed').click();
    await expect(page.getByTestId('round-run-message')).toHaveText('Studio is still starting. Try again in a minute.');
    await expect(page.getByTestId('round-run-menu')).toHaveCount(0);
    await expect(page.getByTestId('round-run')).toHaveText('Run again');
    expect(server.started).toEqual([{ scope: 'changed' }, { scope: 'changed', allowOverLimit: true }]);

    const off = { status: 409, body: { errorCode: 'switched-off', error: 'The morning round is switched off.' } };
    server.plans = { changed: off, all: off };
    await page.getByTestId('round-run').click();
    await expect(page.getByTestId('round-run-message')).toHaveText('The morning round is switched off.');
    await expect(page.getByTestId('round-run-menu')).toHaveCount(0);
    await expect(page.locator('article[data-testid^="round-tile-"]')).toHaveCount(6);
  });
});

test.describe('the overview of a project', () => {
  test.use(DESKTOP);

  test('the Owner sees the round at the top, without the reads of the live figures', async ({ page }) => {
    const traffic = await mockRound(page);
    await mockOverview(page);
    await mockBoard(page);
    await openOverview(page);
    await expect(tile(page, 5).getByTestId('round-tile-headline')).toHaveText(TITLES[5]);
    expect(traffic.sent.filter(request => /\/(bugs|cycle-time|deploy\/operations|deployments\/page)$/.test(request.path))).toEqual([]);
    const [block, numbers] = await Promise.all([page.getByTestId('round-board').boundingBox(), page.getByTestId('project-overview-tokens').boundingBox()]);
    expect(block!.y).toBeLessThan(numbers!.y);
    await tile(page, 3).getByTestId('round-tile-report').click();
    await expect(page.getByTestId('morning-round-name')).toHaveText('Jordan');
    expect(traffic.errors).toEqual([]);
  });

  test('a board that fails leaves the rest of the overview as it is', async ({ page }) => {
    const traffic = await mockRound(page);
    await mockOverview(page);
    await mockBoard(page);
    let fails = true;
    await page.route('**/morning-round/board', route => fails ? route.fulfill({ status: 500, body: '' }) : route.fallback());
    await openOverview(page);
    await expect(page.getByTestId('project-overview-tokens-7d')).toContainText('831K');
    await expect(page.getByTestId('round-board-missing')).toContainText('Some parts of the round could not be read.');
    await expect(tile(page, 3).getByTestId('round-tile-headline')).toHaveText(TITLES[3]);
    await expect(tile(page, 3).getByTestId('round-tile-figure'), 'the live figure stands in').toContainText('Open bugs');
    fails = false;
    await page.getByTestId('morning-round-retry').click();
    await expect(tile(page, 3).getByTestId('round-tile-figure')).toContainText(widgets[3].headline.value);
    await expect(page.getByTestId('round-board-missing')).toHaveCount(0);
    expect(traffic.errors).toEqual([]);
  });

  test('a person who is not the Owner has no block, and nothing is asked', async ({ page }) => {
    const traffic = await mockRound(page);
    await mockOverview(page);
    await mockBoard(page);
    const session = { profile: 'networked', bootstrapRequired: false, authenticated: true, secondFactorEnrollmentRequired: false,
      user: { id: 'u-2', username: 'kim', displayName: 'Kim', role: 'operator', projects: ['PROJ-001'], disabled: false, mustChangePassword: false, hasFactor: true } };
    await page.route(/\/api\/(v1\/studio\/)?auth\/status/, route => json(route, session));
    await openOverview(page);
    await expect(page.getByTestId('project-overview-tokens-7d')).toContainText('831K');
    await expect(page.getByTestId('round-board')).toHaveCount(0);
    expect(roundRequests(traffic)).toEqual([]);
  });

  test('a project without a round has no block while the round is switched off', async ({ page }) => {
    const traffic = await mockRound(page);
    await mockOverview(page);
    await openOverview(page);
    await expect(page.getByTestId('project-overview-tokens-7d')).toContainText('831K');
    await expect.poll(() => roundRequests(traffic).map(request => request.path.split('/').at(-1))).toEqual(['morning-round', 'settings']);
    await expect(page.getByTestId('round-board')).toHaveCount(0);
  });
});

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`screenshots at ${width} px`, () => {
    test.use(options);

    for (const theme of ['light', 'dark'] as const) {
      test(`start page, menu and overview in ${theme}`, async ({ page }) => {
        const traffic = await mockRound(page);
        await mockOverview(page);
        await mockBoard(page);
        await setTheme(page, theme);
        await openRound(page);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await expect(tile(page, 5).getByTestId('round-tile-headline')).toBeVisible();
        await expectNoHorizontalOverflow(page, `start ${width} px`);
        if (width === 390) await expectTouchTargets(page, 'start');
        const height = width === 390 ? 2300 : 1000;
        await capture(page, `start-${width}--${theme}`, height);
        await page.setViewportSize(options.viewport);
        await page.getByTestId('round-run').click();
        await expect(page.getByTestId('round-run-all')).toContainText('above');
        await expectNoHorizontalOverflow(page, `menu ${width} px`);
        await capture(page, `menu-${width}--${theme}`);
        // The phone opens the phone view first; the overview stands behind "Open the full Studio".
        await page.evaluate(key => sessionStorage.setItem(key, '1'), FULL_STUDIO_KEY);
        await load(page, OVERVIEW);
        await expect(tile(page, 5).getByTestId('round-tile-headline')).toBeVisible();
        await expectNoHorizontalOverflow(page, `overview ${width} px`);
        await capture(page, `overview-${width}--${theme}`, height + 500);
        expect(traffic.errors).toEqual([]);
      });
    }
  });
}

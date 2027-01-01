import { expect, test, type Page } from '@playwright/test';
import type { RoundSpeech } from '../../src/app/features/round-player/models/round-speech';
import type { Chart, RoundWidget } from '../../src/app/features/report-widgets/models/round-widget';
import { CHARTS, notMeasured, widgetOf } from '../../src/app/features/report-widgets/testing/round-widgets.fixture';
import { FULL_STUDIO_KEY, PHONES, expectNoHorizontalOverflow, json, load, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { MANIFEST, TEAM, expectTouchTargets, mockRound, openRound, unlisted, type Traffic } from '../helpers/morning-round';
import { silence, sounding, trackSound } from '../helpers/round-sound';

/**
 * AGT-5609, AGT-5629: the round of the day as six tiles with "Run again" and the player, at the top of
 * a project's overview and on the start page of the sub-app. The backend is
 * mocked and the clock stands on Monday, 28 December 2026, 09:10. Screenshots
 * at 1440 and 390 px in light and dark go to `JOB_RESULTS_DIR/morning-round-board/`.
 * Every sound is a silent file; the player itself has its own spec (AGT-5607).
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
/** Two parts per member, each planned with 5 s. The members in `silent` have no text. */
function speech(state: RoundSpeech['state'] = 'ready', silent: readonly number[] = []): RoundSpeech {
  return { state, members: TEAM.flatMap((member, index) => silent.includes(index) ? [] : [{
    instanceId: `TMI-${index + 1}`, roleId: member.role, voice: 'calm', rate: 1, fixedParts: null,
    parts: [member.says, 'Nothing else needs you today.'].map((text, part) => ({ text, seconds: 5, levels: [40, 100, 60], url: `/api/speech/sounds/TMI-${index + 1}-${part + 1}` })),
  }]) };
}
const budgets = TEAM.map((person, i) => ({ instanceId: `TMI-${i + 1}`, roleId: person.role, tokensLeft: i === 1 ? 5000 : 64_000 }));
const allMembers = budgets.map(row => ({ ...row, estimatedTokens: row.roleId === 'quality-lead' ? 20_500 : 17_000 }));
const settings = { enabled: true, days: 'working', start: '07:00', memberBudgets: budgets, nextRunUtc: '2026-12-29T06:00:00Z' };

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
  speech: RoundSpeech;
  /** Length of every sound file in seconds. */
  sound: number;
}

async function mockBoard(page: Page, change: Partial<Server> = {}): Promise<Server> {
  const server: Server = {
    day: { date: TODAY, members: TEAM.map((_, index) => written(index)) }, runs: [],
    plans: {
      changed: { status: 200, body: { instanceIds: ['TMI-5', 'TMI-6'], estimatedTokens: 27_000, tokensLeft: 128_000, memberBudgets: budgets.slice(4), requiresConfirmation: false } },
      all: { status: 200, body: {
        instanceIds: budgets.map(row => row.instanceId), estimatedTokens: 105_500, tokensLeft: 325_000, requiresConfirmation: true,
        memberBudgets: allMembers,
      } },
    },
    start: { status: 202, body: { runId: 'RUN-2' } }, started: [], speech: speech(), sound: 20, ...change,
  };
  const root = '**/api/projects/Fixture%20Project/morning-round';
  await page.route(root, route => json(route, { projectId: 'PROJ-001', ...server.day }));
  await page.route(`${root}/board`, route => json(route, board));
  await page.route(`${root}/settings`, route => json(route, settings));
  await trackSound(page);
  await page.route(`${root}/speech`, route => json(route, server.speech));
  await page.route('**/api/speech/sounds/*', route => route.fulfill({ contentType: 'audio/wav', body: silence(server.sound) }));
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
const listen = (page: Page, index: number) => tile(page, index).getByTestId('member-play');
const speaking = (page: Page) => page.locator('article[data-speaking]');
/** Share of the tile the progress covers. */
const covered = (page: Page, index: number) => tile(page, index).evaluate(card => new DOMMatrix(getComputedStyle(card, '::before').transform).a);
const roundRequests = (traffic: Traffic) => traffic.sent.filter(request => request.path.includes('/morning-round'));

async function openOverview(page: Page): Promise<void> {
  await page.goto(OVERVIEW);
  await expect(page.getByTestId('project-overview-dashboard')).toBeVisible({ timeout: 30_000 });
}

async function openTiles(page: Page): Promise<void> {
  await openRound(page);
  await expect(page.getByTestId('round-play')).toBeVisible();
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

test.describe('listening', () => {
  test.use(DESKTOP);

  test('the round plays below the tiles, "Next" goes on and "Stop" removes who speaks', async ({ page }) => {
    const traffic = await mockRound(page);
    await mockBoard(page);
    await openTiles(page);
    // Two parts for all: 6 x 10.35 + 5 x 0.7 s.
    await expect(page.getByTestId('round-play')).toHaveText(/Play the round\s+1:06/);
    await expect(page.getByRole('slider', { name: 'Time I have' })).toBeVisible();
    expect(await sounding(page), 'no sound without a click').toBe(0);
    await page.getByTestId('round-play').click();
    await expect(tile(page, 0)).toHaveAttribute('data-speaking', '');
    await expect(speaking(page)).toHaveCount(1);
    await expect.poll(() => covered(page, 0)).toBeGreaterThan(0.02);
    expect(await covered(page, 0)).toBeLessThan(0.9);
    await expect(page.getByTestId('round-speaker-name')).toHaveText('Rowan');
    await expect(page.getByTestId('round-speaker-face')).toBeVisible();
    await expect(page.getByTestId('round-speaker-text').locator('[data-now]')).toHaveCount(1);
    await expect(page.getByTestId('round-shorter')).toBeVisible();
    await expect(page.getByTestId('round-more')).toBeVisible();
    const [title, play, run, last, words] = await Promise.all([page.getByTestId('round-board-times'), page.getByTestId('round-stop'), page.getByTestId('round-run'),
      tile(page, 5), page.getByTestId('round-speaker-text')].map(part => part.boundingBox()));
    expect(play!.x, 'the player is right of the title').toBeGreaterThan(title!.x + title!.width);
    expect(play!.x + play!.width, 'and left of the actions').toBeLessThan(run!.x);
    expect(words!.y, 'who speaks is below the tiles').toBeGreaterThan(last!.y + last!.height);

    await page.getByTestId('round-next').click();
    await expect(tile(page, 1)).toHaveAttribute('data-speaking', '');
    await expect(speaking(page)).toHaveCount(1);
    await expect(tile(page, 0).getByTestId('round-tile-heard')).toHaveText('Heard');
    await expect(page.getByTestId('round-tile-heard')).toHaveCount(1);
    await expect(page.getByTestId('round-speaker-name')).toHaveText('Casey');
    await page.getByTestId('round-stop').click();
    await expect(page.getByTestId('round-speaker-text')).toHaveCount(0);
    await expect(speaking(page)).toHaveCount(0);
    expect(await sounding(page)).toBe(0);
    await expect(page.getByTestId('round-tile-heard'), 'what was heard stays marked').toHaveCount(1);
    expect(unlisted(traffic, MANIFEST.reads)).toEqual([]);
    expect(traffic.errors).toEqual([]);
  });

  test('a tile plays only its member, takes the sound over from the round and marks the member as heard', async ({ page }) => {
    const traffic = await mockRound(page);
    const server = await mockBoard(page, { speech: speech('ready', [4]) });
    await openTiles(page);
    await expect(listen(page, 3)).toHaveText(/Play Jordan\s+0:10/);
    await expect(tile(page, 4), 'a member without a text has no button').toContainText('Riley');
    await expect(tile(page, 4).getByRole('button')).toHaveCount(0);
    await page.getByTestId('round-play').click();
    await expect(tile(page, 0)).toHaveAttribute('data-speaking', '');
    server.sound = 0.6;
    await listen(page, 3).click();
    await expect(tile(page, 3)).toHaveAttribute('data-speaking', '');
    await expect(speaking(page)).toHaveCount(1);
    await expect(page.getByTestId('round-play'), 'the round has stopped').toBeVisible();
    await expect(page.getByTestId('round-speaker-text')).toHaveCount(1);
    await expect(tile(page, 3).getByTestId('round-speaker-text')).toContainText(TEAM[3].says);
    await expect(tile(page, 3).getByTestId('round-tile-heard')).toBeVisible();
    await expect(speaking(page), 'nobody follows').toHaveCount(0);
    const sounds = traffic.sent.map(request => request.path).filter(path => path.startsWith('/api/speech/sounds/TMI-4'));
    expect([...new Set(sounds)]).toEqual(['/api/speech/sounds/TMI-4-1', '/api/speech/sounds/TMI-4-2']);
    expect(await sounding(page)).toBe(0);

    server.sound = 20;
    await listen(page, 0).click();
    await expect.poll(() => sounding(page)).toBe(1);
    await tile(page, 0).getByTestId('member-stop').click();
    await expect(page.getByTestId('round-speaker-text')).toHaveCount(0);
    expect(await sounding(page)).toBe(0);
    expect(traffic.errors).toEqual([]);
  });

  for (const [state, words] of [
    ['off', 'The spoken round is switched off for this project.'], ['no-key', 'Studio has no key for the voice service yet.'],
    ['limit', 'The limit for spoken text is reached.'],
  ] as const) {
    test(`"${state}" is said once, without buttons to listen, and the page stays usable`, async ({ page }) => {
      const traffic = await mockRound(page);
      await mockBoard(page, { speech: speech(state) });
      await openRound(page);
      const notice = page.getByTestId(`round-notice-${state}`).filter({ visible: true });
      await expect(notice).toHaveCount(1);
      await expect(notice).toContainText(words);
      await expect(page.getByTestId('round-play')).toHaveCount(0);
      await expect(page.getByTestId('member-play')).toHaveCount(0);
      await expect(page.getByText(TEAM[0].says).filter({ visible: true }), 'the notice is short').toHaveCount(0);
      await capture(page, `${state}-1440--light`);
      await tile(page, 3).getByTestId('round-tile-report').click();
      await expect(page.getByTestId('morning-round-name')).toHaveText('Jordan');
      expect(traffic.errors).toEqual([]);
    });
  }

  test('the sound stops with the page: overview, start page and report', async ({ page }) => {
    await mockRound(page);
    await mockOverview(page);
    await mockBoard(page);
    await openOverview(page);
    await page.getByTestId('round-play').click();
    await expect.poll(() => sounding(page)).toBe(1);
    await page.evaluate(() => { location.hash = '#/apps/morning-round/fixture-project/all'; });
    await expect(page.getByTestId('morning-round')).toBeVisible();
    await expect.poll(() => sounding(page)).toBe(0);
    await listen(page, 2).click();
    await expect.poll(() => sounding(page)).toBe(1);
    await tile(page, 3).getByTestId('round-tile-report').click();
    await expect(page.getByTestId('morning-round-name')).toHaveText('Jordan');
    expect(await sounding(page)).toBe(0);
  });

  test('a run that replaces the texts takes the player away, and the new sound is read after it', async ({ page }) => {
    await mockRound(page);
    const server = await mockBoard(page);
    await openTiles(page);
    await listen(page, 0).click();
    await expect.poll(() => sounding(page)).toBe(1);
    await page.getByTestId('round-run').click();
    await page.getByTestId('round-run-start-changed').click();
    await expect(page.getByTestId('round-player')).toHaveCount(0);
    await expect(page.getByTestId('member-play')).toHaveCount(0);
    expect(await sounding(page)).toBe(0);
    server.speech = speech('ready', [0]);
    server.runs = [run(Array<RunState>(6).fill('written'), '2026-12-28T08:12:00Z')];
    await expect(listen(page, 1)).toBeVisible({ timeout: 10_000 });
    await expect(listen(page, 0)).toHaveCount(0);
  });

  test('the players return while the members read each other, and the new sound is read once', async ({ page }) => {
    const traffic = await mockRound(page);
    const server = await mockBoard(page);
    await openTiles(page);
    const reads = () => traffic.sent.filter(request => request.path.endsWith('/morning-round/speech')).length;
    expect(reads()).toBe(1);
    await page.getByTestId('round-run').click();
    await page.getByTestId('round-run-start-changed').click();
    await expect(page.getByTestId('round-player')).toHaveCount(0);
    server.runs = [run(['written', 'written', 'written', 'failed', 'running', 'waiting'])];
    await expect(page.getByTestId('round-board-times')).toHaveText('Writing, 4 of 6 done', { timeout: 10_000 });
    await expect(page.getByTestId('round-player')).toHaveCount(0);

    server.speech = speech('ready', [3]);
    server.runs = [run(['written', 'written', 'written', 'failed', 'written', 'written'])];
    await expect(page.getByTestId('round-board-times')).toHaveText('Written, the members read each other', { timeout: 10_000 });
    await expect(page.getByTestId('round-play')).toBeVisible();
    await expect(listen(page, 3), 'the member without a new text').toHaveCount(0);
    await listen(page, 1).click();
    await expect.poll(() => sounding(page)).toBe(1);

    // The end of the run changes no text: what plays goes on, and nothing is read again.
    server.runs = [run(['written', 'written', 'written', 'failed', 'written', 'written'], '2026-12-28T08:12:00Z')];
    await expect(page.getByTestId('round-board-times')).toContainText('Today', { timeout: 10_000 });
    expect(await sounding(page)).toBe(1);
    expect(reads()).toBe(2);
    expect(traffic.errors).toEqual([]);
  });
});

test.describe('"Run again"', () => {
  test.use(DESKTOP);

  test('a short screen scrolls the balances with the keyboard and returns focus on Escape', async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 480 });
    const traffic = await mockRound(page);
    const server = await mockBoard(page);
    await openRound(page);
    const trigger = page.getByTestId('round-run');
    const menu = page.getByTestId('round-run-menu');
    await trigger.click();
    const all = page.getByTestId('round-run-all');
    await expect(all).toContainText('Casey needs 12,000 more');
    await expect(menu).toBeFocused();
    const confirm = page.getByTestId('round-run-confirm-all');
    await all.getByText('All six', { exact: true }).click();
    await expect(confirm).not.toBeInViewport();
    await page.getByTestId('round-run-balance-all-TMI-2').click();
    expect(server.started).toEqual([]);
    await menu.focus();
    await page.keyboard.press('End');
    await expect.poll(() => menu.evaluate(el => el.scrollTop)).toBeGreaterThan(0);
    await expect(confirm).toBeInViewport({ ratio: 1 });
    await page.keyboard.press('Home');
    await expect.poll(() => menu.evaluate(el => el.scrollTop)).toBe(0);
    await page.keyboard.press('Escape');
    await expect(trigger).toBeFocused();
    expect(traffic.errors).toEqual([]);
  });

  test('"Only new figures" names who writes, and the tiles follow the run', async ({ page }) => {
    const traffic = await mockRound(page);
    const server = await mockBoard(page);
    await openRound(page);
    await page.getByTestId('round-run').click();
    const changed = page.getByTestId('round-run-changed');
    await expect(changed).toContainText('Riley');
    await expect(changed).toContainText('Quinn');
    await expect(changed).toContainText('About 13,500 tokens each');
    expect(server.started).toEqual([]);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('round-run-menu')).toHaveCount(0);
    await expect(page.getByTestId('round-run')).toBeFocused();
    await page.getByTestId('round-run').click();
    await expect(page.getByTestId('round-run-menu')).toBeVisible();
    await page.getByRole('heading', { name: 'Morning round' }).last().click();
    await expect(page.getByTestId('round-run-menu')).toHaveCount(0);

    await page.getByTestId('round-run').click();
    await page.getByTestId('round-run-start-changed').click();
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

  test('"All six" asks for confirmation when one member has too few weekly tokens', async ({ page }) => {
    await mockRound(page);
    const server = await mockBoard(page);
    server.plans.changed = { status: 409, body: { errorCode: 'nothing-to-run', error: 'Nothing changed.' } };
    await openRound(page);
    await page.getByTestId('round-run').click();
    await expect(page.getByTestId('round-run-none-changed')).toHaveText('No figures changed since the last reports.');
    const all = page.getByTestId('round-run-all');
    await expect(all).toContainText('About 105,500 tokens in total');
    await expect(page.getByTestId('round-run-confirm-all')).toHaveAccessibleName('Exceed weekly budget once for all six');
    await expect(all).toContainText('Casey needs 12,000 more');
    await expect(all).toContainText('5,000');
    expect(server.started).toEqual([]);
    await capture(page, 'budget-1440--light');
    await page.getByTestId('round-run-confirm-all').click();
    await expect(page.getByTestId('round-run')).toHaveText('Running');
    expect(server.started).toEqual([{ scope: 'members', instanceIds: budgets.map(row => row.instanceId), allowOverLimit: true }]);
  });

  for (const theme of ['light', 'dark'] as const) {
    test(`the quality lead needs confirmation for the possible second look in ${theme}`, async ({ page }) => {
      await mockRound(page);
      const server = await mockBoard(page);
      const members = allMembers.map(row => ({ ...row, tokensLeft: row.roleId === 'quality-lead' ? 17_000 : 64_000 }));
      server.plans.changed = { status: 409, body: { errorCode: 'nothing-to-run', error: 'Nothing changed.' } };
      server.plans.all = { status: 200, body: {
        instanceIds: members.map(row => row.instanceId), estimatedTokens: 105_500, tokensLeft: 337_000,
        memberBudgets: members, requiresConfirmation: true,
      } };
      await setTheme(page, theme);
      await openRound(page);
      await page.getByTestId('round-run').click();
      const quality = page.getByTestId('round-run-balance-all-TMI-4');
      await expect(quality.getByRole('cell')).toHaveText(['20,500', '17,000']);
      await expect(quality).toContainText('Jordan needs 3,500 more');
      await expect(page.getByTestId('round-run-all')).not.toContainText('Casey needs');
      await expect(page.getByTestId('round-run-confirm-all')).toHaveAccessibleDescription(/Jordan needs 3,500 more/);
      expect(server.started).toEqual([]);
      await capture(page, `after-1440-${theme}`);
    });
  }

  test('a limit reached meanwhile asks again, and a refusal stands beside the button', async ({ page }) => {
    await mockRound(page);
    const server = await mockBoard(page, { start: { status: 409, body: { errorCode: 'over-limit', estimatedTokens: 27_000, tokensLeft: 72_000,
      instanceIds: ['TMI-5', 'TMI-6'], memberBudgets: [{ ...budgets[4], tokensLeft: 8_000 }, budgets[5]], requiresConfirmation: true } } });
    await openRound(page);
    await page.getByTestId('round-run').click();
    await page.getByTestId('round-run-start-changed').click();
    await expect(page.getByTestId('round-run-confirm-changed')).toHaveAccessibleName('Exceed weekly budget once for new figures');
    await expect(page.getByTestId('round-run-menu')).toBeFocused();
    await expect(page.getByTestId('round-run-changed')).toContainText('Riley needs 5,500 more');
    server.start = { status: 503, body: { errorCode: 'studio-starting', error: 'Studio is still starting. Try again in a minute.' } };
    await page.getByTestId('round-run-confirm-changed').click();
    await expect(page.getByTestId('round-run-message')).toHaveText('Studio is still starting. Try again in a minute.');
    await expect(page.getByTestId('round-run-menu')).toHaveCount(0);
    await expect(page.getByTestId('round-run')).toHaveText('Run again');
    expect(server.started).toEqual([{ scope: 'changed' }, { scope: 'members', instanceIds: ['TMI-5', 'TMI-6'], allowOverLimit: true }]);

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
        await mockBoard(page, { sound: 8 });
        await setTheme(page, theme);
        await openRound(page);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await expect(tile(page, 5).getByTestId('round-tile-headline')).toBeVisible();
        await expectNoHorizontalOverflow(page, `start ${width} px`);
        if (width === 390) {
          await expectTouchTargets(page, 'start');
          const [times, play, setup] = await Promise.all(['round-board-times', 'round-play', 'round-board-setup'].map(id => page.getByTestId(id).boundingBox()));
          expect([times!.y, play!.y, setup!.y], 'title, player, actions').toEqual([times!.y, play!.y, setup!.y].sort((a, b) => a - b));
        }
        const height = width === 390 ? 2300 : 1000;
        await capture(page, `start-${width}--${theme}`, height);
        await page.getByTestId('round-play').click();
        await page.getByTestId('round-next').click();
        await expect.poll(() => covered(page, 1)).toBeGreaterThan(0.25);
        await expectNoHorizontalOverflow(page, `round plays ${width} px`);
        const [controls, words, firstTile, lastTile] = await Promise.all([page.getByTestId('round-time'), page.getByTestId('round-speaker-text'), tile(page, 0), tile(page, 5)].map(part => part.boundingBox()));
        if (width === 390) {
          expect(words!.y, 'who speaks is below the controls').toBeGreaterThan(controls!.y);
          expect(words!.y + words!.height, 'and above the tiles').toBeLessThan(firstTile!.y);
        } else expect(words!.y, 'who speaks is below the tiles').toBeGreaterThan(lastTile!.y);
        await capture(page, `round-plays-${width}--${theme}`, width === 390 ? 2900 : 1300);
        await listen(page, 3).click();
        await expect.poll(() => covered(page, 3)).toBeGreaterThan(0.25);
        await expectNoHorizontalOverflow(page, `member plays ${width} px`);
        if (width === 390) await expectTouchTargets(page, 'member plays');
        await capture(page, `member-plays-${width}--${theme}`, width === 390 ? 2600 : 1100);
        await tile(page, 3).getByTestId('member-stop').click();
        await page.setViewportSize(options.viewport);
        await page.getByTestId('round-run').click();
        await expect(page.getByTestId('round-run-confirm-all')).toHaveAccessibleName('Exceed weekly budget once for all six');
        await expect(page.getByTestId('round-run-all')).toBeInViewport({ ratio: 1 });
        await expect(page.getByTestId('round-run-menu')).toBeFocused();
        await expectNoHorizontalOverflow(page, `menu ${width} px`);
        expect((await page.consoleMessages()).filter(message => message.type() === 'error')).toEqual([]);
        await capture(page, `menu-${width}--${theme}`);
        await page.keyboard.press('Escape');
        await expect(page.getByTestId('round-run')).toBeFocused();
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

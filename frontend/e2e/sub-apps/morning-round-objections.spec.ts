import { expect, test, type Page } from '@playwright/test';
import type { RoundAnswer, RoundEntry, RoundObjection, RoundObjections } from '../../src/app/features/sub-apps/morning-round/models/round-record';
import type { RoundSpeech } from '../../src/app/features/round-player/models/round-speech';
import type { RoundBoard } from '../../src/app/features/report-widgets/models/round-widget';
import { CHARTS, widgetOf } from '../../src/app/features/report-widgets/testing/round-widgets.fixture';
import { PHONES, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { START, TEAM, expectOnlyListedReads, expectTouchTargets, mockRound, openRound } from '../helpers/morning-round';

/**
 * AGT-5547: an objection stands on the page of the member it is about, and the
 * start page says when nobody objected. The backend is mocked and the clock
 * stands at 28 December 2026, 09:10 in Berlin. Screenshots at 1440 and 390 px
 * in light and dark go to `JOB_RESULTS_DIR/morning-round-objections/`.
 */

const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const TODAY = '2026-12-28';
const HOSTING = '/#/apps/morning-round/fixture-project/deployment-hosting';
const store = phoneCapture('morning-round-objections');

/** Jordan, the quality lead, objects to the text of Sam, who answers for the hosting. */
const OBJECTION: RoundObjection = {
  toInstanceId: 'TMI-3',
  text: 'Your backups count as good because a file exists. The last restore was on {f:restore.last}, and FIX-31 still waits.',
  sources: [{ kind: 'card', ref: 'FIX-31' }, { kind: 'figure', ref: 'environments' }], facts: [{ id: 'restore.last', value: '2 November' }],
};

function written(index: number, objection: RoundObjection | null = null): RoundEntry {
  const member = TEAM[index];
  return {
    roleId: member.role, instanceId: `TMI-${index + 1}`, state: 'written', changedAtUtc: '2026-12-28T06:20:00Z',
    text: {
      writtenAtUtc: '2026-12-28T06:20:00Z', say: member.says, mark: 'derived', details: [], sources: [{ kind: 'figure', ref: member.figure }],
      questions: [], decisionNotes: [], facts: [], objection,
      report: { title: member.says, parts: {
        happened: 'The figures of the night are in, and one of them moved.', reason: 'The change of Friday reached every server.',
        next: 'I look at it again at noon.', unknown: 'Whether it stays this way until Thursday.',
      } },
    },
  };
}

/** One chart for every member, in the order of the team: Sam counts the backups Jordan asks about. */
const WIDGETS = [CHARTS.deadlines, CHARTS.columns, CHARTS.list, CHARTS.runs, CHARTS.bars, CHARTS.line].map(chart => widgetOf(chart));
const BOARD: RoundBoard = { date: TODAY, members: TEAM.map((member, index) => ({
  roleId: member.role, instanceId: `TMI-${index + 1}`,
  key: [
    { value: '2 of 3', words: 'environments run', compare: 'yesterday all three', judgement: 'worse' },
    { value: '4 of 4', words: 'backups are fresh', compare: 'as yesterday', judgement: 'good' },
    { value: '9 days', words: 'until a certificate ends', compare: 'it renews itself', judgement: 'watch' },
  ],
  comparison: { columns: ['Today', 'Yesterday', 'Last week'], rows: [{ label: 'Environments that run', values: ['2', '3', '3'], judgement: 'worse' }] },
  widgets: [WIDGETS[index]], overview: WIDGETS[index].id, report: [WIDGETS[index].id],
})) };

const SETTINGS = { enabled: true, days: 'working', start: '07:00', tokenLimit: 120_000, tokensUsedToday: 90_000, nextRunUtc: '2026-12-29T06:00:00Z' };

const texts = (objections: Record<number, RoundObjection> = {}) => TEAM.map((_, index) => written(index, objections[index]));

async function open(page: Page, address: string, round: Omit<RoundAnswer, 'date'> & { date?: string }, runs: object[] = [], speech?: RoundSpeech) {
  const traffic = await mockRound(page);
  await page.route(/\/morning-round(?:\?.*)?$/, route => json(route, { date: TODAY, ...round }));
  await page.route('**/api/projects/*/morning-round/board', route => json(route, BOARD));
  await page.route('**/api/projects/*/morning-round/settings', route => json(route, SETTINGS));
  await page.route('**/api/projects/*/morning-round/runs**', route => json(route, runs));
  await page.route('**/api/tasks/reference-status', route => {
    const { keys } = route.request().postDataJSON() as { keys: string[] };
    return json(route, { items: keys.map(key => ({ key, exists: true, taskKey: key, title: key, lane: '2-ready', projectId: 'PROJ-001' })) });
  });
  if (speech) await page.route('**/api/projects/*/morning-round/speech', route => json(route, speech));
  const again = page.url() !== 'about:blank';
  await openRound(page, address);
  // The same address again keeps the page and its answers.
  if (again) await page.reload();
  return traffic;
}

async function capture(page: Page, name: string): Promise<void> {
  await expectNoHorizontalOverflow(page, name);
  await page.evaluate(() => Promise.all([...document.images].map(image => image.decode())));
  // The page scrolls inside the frame: the window becomes as high as the page.
  const { width, height } = page.viewportSize()!;
  const rest = await page.getByTestId('sub-app-page').evaluate(main => main.scrollHeight - main.clientHeight);
  await page.setViewportSize({ width, height: height + rest });
  await store(page, name);
  await page.setViewportSize({ width, height });
}

const objections = (page: Page) => page.getByTestId('morning-round-objections');
const note = (page: Page) => page.getByTestId('round-board-objections');

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`screenshots at ${width} px`, () => {
    test.use(options);
    for (const theme of ['light', 'dark'] as const) {
      test(`the member page and the start page in ${theme}`, async ({ page }) => {
        const errors: string[] = [];
        page.on('pageerror', error => errors.push(error.message));
        page.on('console', message => { if (message.type() === 'error') errors.push(`${message.text()} ${message.location().url}`); });
        await setTheme(page, theme);
        await open(page, HOSTING, { members: texts({ 3: OBJECTION }), objections: { state: 'raised' } });
        await expect(objections(page)).toBeVisible();
        await expect(page.getByTestId('morning-round-key-figures')).toBeVisible();
        await expect(page.getByTestId('morning-round-board-failed')).toHaveCount(0);
        if (width === 390) await expectTouchTargets(page, 'objection');
        await capture(page, `member-${width}-${theme}`);
        await page.unrouteAll();
        await open(page, START, { members: texts(), objections: { state: 'none' } });
        await expect(note(page)).toHaveText('Nobody objected today.');
        await capture(page, `start-${width}-${theme}`);
        expect(errors, 'console and page errors').toEqual([]);
      });
    }
  });
}

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('an objection names its author, fills its own values and links its sources', async ({ page }) => {
    const traffic = await open(page, HOSTING, { members: texts({ 3: OBJECTION, 4: { ...OBJECTION, toInstanceId: 'TMI-1' } }), objections: { state: 'raised' } });
    await expect(objections(page).getByRole('heading')).toHaveText('Objection');
    await expect(objections(page).getByRole('listitem').first()).toContainText('Jordan, Quality lead');
    await expect(page.getByTestId('morning-round-objection')).toHaveCount(1);
    await expect(objections(page)).toContainText('The last restore was on 2 November, and FIX-31 still waits.');
    await expect(objections(page).getByRole('link', { name: 'FIX-31' })).toHaveAttribute('href', /#\/tasks\/FIX-31$/);
    await expect(objections(page).getByTestId('morning-round-lane')).toHaveText('Ready');
    await expect(objections(page).getByTestId('morning-round-mark'), 'an objection has no mark').toHaveCount(0);

    // The author's own page does not repeat it.
    await page.getByTestId('morning-round-next').click();
    await expect(page.getByTestId('morning-round-name')).toHaveText('Jordan');
    await expect(objections(page)).toHaveCount(0);
    expectOnlyListedReads(traffic);
  });

  test('the start page is silent about a round with objections and one that asked nobody', async ({ page }) => {
    await open(page, START, { members: texts({ 3: OBJECTION }), objections: { state: 'raised' } });
    await expect(page.getByTestId('round-board')).toBeVisible();
    await expect(note(page)).toHaveCount(0);
    await page.unrouteAll();
    await open(page, START, { members: texts() });
    await expect(note(page)).toHaveCount(0);
  });

  test('the start page says why nobody was asked', async ({ page }) => {
    await open(page, START, { members: texts(), objections: { state: 'skipped', reason: 'over-limit' } });
    await expect(note(page)).toHaveText('Nobody was asked for an objection. The tokens of the morning round are used up for the day.');
  });

  test('while the members read each other the start page says so', async ({ page }) => {
    const members = TEAM.map((member, index) => ({ instanceId: `TMI-${index + 1}`, roleId: member.role, state: 'written', finishedAtUtc: '2026-12-28T08:05:00Z', tokens: 1, skills: [] }));
    await open(page, START, { members: texts() }, [{ id: 'RUN-1', finishedAtUtc: null, startedBy: { kind: 'schedule', name: 'schedule' }, members }]);
    await expect(page.getByTestId('round-board-times')).toHaveText('Written, the members read each other');
  });

  for (const width of [1100, 1440]) {
    test(`the reason why nobody was asked leaves the player its room at ${width} px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      const parts = ['The night was quiet.', 'I look again at noon.'].map((text, part) => ({ text, seconds: 5, levels: [40, 100, 60], url: `/api/speech/sounds/${part}` }));
      const speech: RoundSpeech = { state: 'ready', members: TEAM.map((member, index) => ({ instanceId: `TMI-${index + 1}`, roleId: member.role, voice: 'calm', rate: 1, fixedParts: null, parts })) };
      const controls = page.locator('app-round-player .controls');
      const widthWith = async (objections: RoundObjections, words: string) => {
        await page.unrouteAll();
        await open(page, START, { members: texts(), objections }, [], speech);
        await expect(note(page)).toContainText(words);
        await expect(controls).toBeVisible();
        return (await controls.boundingBox())!.width;
      };
      const short = await widthWith({ state: 'none' }, 'Nobody objected today.');
      const long = await widthWith({ state: 'skipped', reason: 'over-limit' }, 'used up for the day.');
      await store(page, `start-skipped-${width}-light`);
      expect(long, 'width of the player beside the long note').toBeGreaterThan(short - 120);
    });
  }
});

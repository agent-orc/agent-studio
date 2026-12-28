import { expect, test, type Page } from '@playwright/test';
import type { RoundAnswer, RoundEntry, RoundRun, RoundStoredText } from '../../src/app/features/sub-apps/morning-round/models/round-record';
import type { RoundBoardMember } from '../../src/app/features/report-widgets/models/round-widget';
import type { RoundSpeech } from '../../src/app/features/round-player/models/round-speech';
import { CHARTS, notMeasured, widgetOf } from '../../src/app/features/report-widgets/testing/round-widgets.fixture';
import { PHONES, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { TEAM, detailOf, expectOnlyListedReads, expectTouchTargets, mockRound, openRound, type Question, type Traffic } from '../helpers/morning-round';
import { silence, sounding, trackSound } from '../helpers/round-sound';

/**
 * AGT-5545: the report page of a member (`#/apps/morning-round/<project>/<role>`):
 * text, figures, charts, comparison and every state it can be in; AGT-5619: its player. The backend is
 * mocked and the clock stands at 28 December 2026, 09:10 in Berlin, a Monday.
 * Screenshots at 1440 and 390 px in light and dark go to `JOB_RESULTS_DIR/morning-round-report/`.
 */

const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const JORDAN = 'TMI-4';
const TODAY = '2026-12-28';
const FRIDAY = '2026-12-25';
const store = phoneCapture('morning-round-report');
const address = (role = 'quality-lead') => `/#/apps/morning-round/fixture-project/${role}`;

const REPORT: RoundStoredText = {
  writtenAtUtc: '2026-12-28T06:40:00Z', say: 'Both new bugs sit in the sign-in.', mark: 'proven',
  details: ['FIX-31 came on Thursday.', 'Neither has a test.'],
  report: { title: '{f:bugs.open} open bugs, and the two new ones sit in the sign-in', parts: {
    happened: 'Two customers could not sign in with a second device. FIX-31 and FIX-32 describe the same <b>form</b>, and {f:bugs.open} bugs are open in all.',
    reason: 'The form keeps the first device in its state. No test opens it a second time.',
    next: 'I write the missing test first. Then the fix can go out with the next deploy.',
    unknown: 'Whether older versions of the form are affected as well.',
  } },
  sources: [{ kind: 'card', ref: 'FIX-31' }, { kind: 'card', ref: 'FIX-32' }, { kind: 'figure', ref: 'bugs' }],
  questions: [
    { question: 'Which of the two do we fix first?', answer: 'FIX-31. It blocks the sign-in, FIX-32 only shows a wrong text.', mark: 'proven', sources: [{ kind: 'card', ref: 'FIX-31' }] },
    { question: 'Why did no test find it?', answer: 'Every test signs in once, so the second device never appears.', mark: 'derived', sources: [{ kind: 'goal', ref: 'GOAL-1' }] },
    { question: 'How many people are affected?', answer: 'Nobody measures it. Two people wrote to us.', mark: 'unknown', sources: [] },
  ],
  decisionNotes: [], facts: [{ id: 'bugs.open', value: '4' }],
};

function written(text: RoundStoredText = REPORT, instanceId = JORDAN, roleId = 'quality-lead'): RoundEntry {
  return { roleId, instanceId, state: 'written', changedAtUtc: text.writtenAtUtc, text };
}
const LAST: RoundStoredText = { ...REPORT, writtenAtUtc: '2026-12-25T06:40:00Z', facts: [{ id: 'bugs.open', value: '4' }] };

const WIDGETS = [widgetOf(CHARTS.grid), widgetOf(CHARTS.runs), widgetOf(CHARTS.columns), notMeasured(CHARTS.line, 'pass-rate')];

function board(report: readonly string[], role = 'quality-lead'): RoundBoardMember {
  return {
    roleId: role, instanceId: JORDAN,
    key: [
      { value: '4', words: 'open bugs', compare: '2 more than a week ago', judgement: 'worse' },
      { value: '99.4 %', words: 'of the tests passed', compare: '0.2 points more than in the run before', judgement: 'good' },
      { value: '5', words: 'unstable tests', compare: 'in the last 14 days', judgement: 'watch' },
    ],
    comparison: { columns: ['Today', 'Yesterday', 'Last week'], rows: [
      { label: 'Open bugs', values: ['4', '3', '2'], judgement: 'worse' },
      { label: 'Pass rate', values: ['99.4 %', '99.2 %', '–'], judgement: 'good' },
      { label: 'Time from the report of a bug to its fix', values: ['3 h 20 min', '3 h 20 min', '5 h 10 min'], judgement: 'same' },
    ] },
    widgets: WIDGETS, overview: 'grid', report: [...report],
  };
}

const RUN: RoundRun = {
  finishedAtUtc: '2026-12-28T06:45:00Z', startedBy: { kind: 'schedule', name: 'schedule' },
  members: [{ instanceId: JORDAN, state: 'written', finishedAtUtc: '2026-12-28T06:40:00Z', tokens: 13_520, skills: ['morning-round', 'quality-report'] }],
};
const again = (state: string, finishedAtUtc: string | null, reason?: string): RoundRun =>
  ({ finishedAtUtc, startedBy: { kind: 'person', name: 'owner' }, members: [{ ...RUN.members[0], state, finishedAtUtc, reason }] });

const SPOKEN = ['Both new bugs sit in the sign-in.', 'FIX-31 came on Thursday.', 'Neither has a test.', 'I write the missing test first.'];
const TIMES = '0:21';

/** Jordan and Riley with four parts of 5 s each; with the pauses each speaks 21 s of the 75 s for the round. */
function speech(state: RoundSpeech['state'] = 'ready'): RoundSpeech {
  return { state, members: state === 'off' ? [] : [[JORDAN, 'quality-lead'], ['TMI-5', 'review-lead']].map(([instanceId, roleId]) => ({
    instanceId, roleId, voice: 'calm', rate: 1, fixedParts: null,
    parts: SPOKEN.map((text, part) => ({ text, seconds: 5, levels: [40, 100, 60], url: `/api/speech/sounds/${instanceId}-${part + 1}` })),
  })) };
}

interface Round {
  /** The stored rounds by day; the newest one answers without a date. */
  rounds?: Record<string, RoundEntry[]>;
  widgets?: readonly string[];
  /** Null: this Studio has no such route. */
  runs?: RoundRun[] | null;
  absent?: string[];
  spoken?: RoundSpeech;
  /** Length of every sound file in seconds. */
  sound?: number;
}

async function openReport(page: Page, { rounds = { [TODAY]: [written()] }, widgets = ['grid', 'runs', 'columns'], runs = [RUN], absent = [], spoken = speech(), sound = 20 }: Round = {}, role = 'quality-lead') {
  const traffic = await mockRound(page, absent);
  await page.route(/\/morning-round(?:\?.*)?$/, route => {
    const day = new URL(route.request().url()).searchParams.get('date') ?? Object.keys(rounds).sort().at(-1) ?? null;
    const answer: RoundAnswer = day && rounds[day] ? { date: day, members: rounds[day] } : { date: null, members: [] };
    return json(route, answer);
  });
  await page.route('**/api/projects/*/morning-round/board', route => json(route, { date: TODAY, members: TEAM.map(member => board(widgets, member.role)) }));
  if (runs) await page.route('**/api/projects/*/morning-round/runs**', route => json(route, runs));
  await page.route('**/api/projects/*/morning-round/speech', route => json(route, spoken));
  await page.route('**/api/speech/sounds/*', route => route.fulfill({ contentType: 'audio/wav', body: silence(sound) }));
  await trackSound(page);
  await page.route('**/api/tasks/reference-status', route => {
    const lanes: Record<string, string> = { 'FIX-31': '3-progress', 'FIX-32': '2-ready' };
    const keys = (route.request().postDataJSON() as { keys: string[] }).keys;
    return json(route, { items: keys.map(key => ({ key, exists: true, taskKey: key, title: key, lane: lanes[key], projectId: 'PROJ-001' })) });
  });
  await openRound(page, address(role));
  await expect(page.getByTestId(`morning-round-member-${role}`)).toBeVisible();
  return traffic;
}

async function capture(page: Page, name: string, full = false): Promise<void> {
  await expectNoHorizontalOverflow(page, name);
  await page.evaluate(() => Promise.all([...document.images].map(image => image.decode())));
  if (full) {
    // The page scrolls inside the frame: the window becomes as high as the page.
    const { width, height } = page.viewportSize()!;
    const rest = await page.getByTestId('sub-app-page').evaluate(main => main.scrollHeight - main.clientHeight);
    await page.setViewportSize({ width, height: height + rest });
    await store(page, name);
    await page.setViewportSize({ width, height });
  } else await store(page, name);
}

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`screenshots at ${width} px`, () => {
    test.use(options);
    for (const theme of ['light', 'dark'] as const) {
      test(`a full report and a failed one in ${theme}`, async ({ page }) => {
        await setTheme(page, theme);
        const traffic = await openReport(page);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        if (width === 390) await expectTouchTargets(page, 'report');
        await capture(page, `report-${width}--${theme}`);
        await page.getByTestId('morning-round-prepared-question').first().click();
        await capture(page, `report-full-${width}--${theme}`, true);
        await page.route('**/api/projects/*/morning-round/runs**', route => json(route, [again('failed', '2026-12-28T07:30:00Z', 'no-host'), RUN]));
        await page.reload();
        await expect(page.getByTestId('morning-round-failed')).toBeVisible();
        await capture(page, `failed-${width}--${theme}`);
        expectOnlyListedReads(traffic);
      });

      test(`the player in ${theme}`, async ({ page }) => {
        await setTheme(page, theme);
        const traffic = await openReport(page);
        await page.getByTestId('morning-round-listen').click();
        // The third word: the mark has moved and stays long enough for the picture.
        await expect(page.getByTestId('round-speaker-text').locator('span').nth(2)).toHaveAttribute('data-now', '');
        if (width === 390) await expectTouchTargets(page, 'player');
        await capture(page, `listen-playing-${width}--${theme}`);
        await capture(page, `listen-playing-full-${width}--${theme}`, true);
        for (const state of ['off', 'no-key', 'limit'] as const) {
          await page.route('**/api/projects/*/morning-round/speech', route => json(route, speech(state)));
          await page.reload();
          await expect(page.getByTestId(`round-notice-${state}`)).toBeVisible();
          await page.getByTestId('morning-round-listen-card').scrollIntoViewIfNeeded();
          await capture(page, `listen-${state}-${width}--${theme}`);
        }
        expectOnlyListedReads(traffic);
      });

      test(`the voice section between the headline and the report in ${theme}`, async ({ page }) => {
        await setTheme(page, theme);
        const traffic = await openReport(page);
        await page.route('**/api/projects/*/voice-conversation', route => json(route, { enabled: true, keyStored: true, canEdit: true }));
        await page.reload();
        await expect(page.getByTestId('morning-round-talk')).toBeVisible();
        await expect(page.locator('[aria-busy="true"]')).toHaveCount(0);
        const [headline, voice, figures, player] = await Promise.all(['report', 'voice', 'key-figures', 'listen-card']
          .map(async id => (await page.getByTestId(`morning-round-${id}`).boundingBox())!));
        expect(voice.y, 'below the headline').toBeGreaterThanOrEqual(headline.y + headline.height);
        expect(figures.y, 'above the figures').toBeGreaterThanOrEqual(voice.y + voice.height);
        expect(player.y).toBeGreaterThan(figures.y);
        expect(voice.height, 'one row, two on a phone').toBeLessThanOrEqual(width === 390 ? 120 : 60);
        await expect(page.getByTestId('morning-round-headline')).toBeInViewport();
        await expect(page.getByTestId('morning-round-listen')).toBeInViewport();
        if (width === 390) await expectTouchTargets(page, 'voice section');
        await capture(page, `voice-section-${width}--${theme}`);
        await capture(page, `voice-section-full-${width}--${theme}`, true);
        expectOnlyListedReads(traffic);
      });
    }
  });
}

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('a full report has its parts in the agreed order', async ({ page }) => {
    const traffic = await openReport(page);
    await expect(page.getByTestId('morning-round-title')).toHaveText('Morning round');
    await expect(page.getByTestId('morning-round-time')).toHaveText('Written today, 07:40');
    await expect(page.getByTestId('morning-round-setup')).toHaveAttribute('href', /#\/apps\/morning-round\/setup$/);
    await expect(page.getByTestId('morning-round-overview')).toHaveAttribute('href', /fixture-project\/all$/);

    const people = page.getByTestId('morning-round-people').getByRole('link');
    await expect(people).toHaveCount(6);
    await expect(page.getByTestId('morning-round-report-of-quality-lead')).toHaveAttribute('aria-current', 'page');
    await expect(page.getByTestId('morning-round-report-of-chief-of-staff')).toContainText('Needs you');
    await expect(page.getByTestId('morning-round-needs-you')).toHaveCount(2);

    await expect(page.getByTestId('morning-round-headline')).toHaveText('4 open bugs, and the two new ones sit in the sign-in');
    await expect(page.getByTestId('morning-round-written')).toHaveText('written today, 07:40');
    await expect(page.getByTestId('morning-round-studio-page')).toHaveAttribute('href', /#\/projects\/PROJ-001\/board$/);
    await expect(page.getByTestId('morning-round-key-figures').getByRole('listitem')).toHaveCount(3);

    const text = page.getByTestId('morning-round-text');
    await expect(text.getByRole('heading')).toHaveText(['What happened', 'Why', 'What I do next', 'What I do not know']);
    await expect(text, 'the text is shown as characters').toContainText('the same <b>form</b>, and 4 bugs are open');
    await expect(text.locator('b')).toHaveCount(0);
    await expect(text.getByTestId('morning-round-mark')).toHaveText('Proven');
    await expect(text.getByRole('link', { name: 'FIX-31' })).toHaveAttribute('href', /#\/tasks\/FIX-31$/);
    await expect(text.getByTestId('morning-round-lane')).toHaveText(['In Progress', 'Ready']);
    await expect(page.getByTestId('morning-round-old-figure')).toHaveCount(0);

    await expect(page.getByTestId('morning-round-comparison').getByRole('columnheader')).toHaveText(['Today', 'Yesterday', 'Last week']);
    await expect(page.getByTestId('morning-round-comparison').getByRole('row').nth(1)).toContainText('Worse');
    const made = page.getByTestId('morning-round-made');
    await expect(made).toContainText('Started by the schedule · 13,520 tokens');
    await expect(made.getByRole('link', { name: 'morning-round' })).toHaveAttribute('href', /morning-round\/setup$/);
    await expect(made.getByRole('link', { name: 'quality-report' })).toHaveAttribute('href', /morning-round\/setup\/quality-lead$/);

    const order = ['title', 'people', 'headline', 'key-figures', 'widgets', 'text', 'prepared', 'next'];
    const tops = await Promise.all(order.map(async id => (await page.getByTestId(`morning-round-${id}`).boundingBox())!.y));
    expect(tops).toEqual([...tops].sort((a, b) => a - b));
    await expect(page.getByTestId('morning-round-previous')).toHaveText('Previous: Sam, Deployment and hosting');
    await page.getByTestId('morning-round-next').click();
    await expect(page.getByTestId('morning-round-name')).toHaveText('Riley');
    expectOnlyListedReads(traffic);
  });

  for (const [count, ids] of [[1, ['grid']], [2, ['grid', 'runs']], [3, ['grid', 'runs', 'columns']]] as const) {
    test(`${count} chosen ${count === 1 ? 'widget' : 'widgets'}`, async ({ page }) => {
      await openReport(page, { widgets: ids });
      const cards = page.getByTestId('morning-round-widgets').locator('app-report-widget-card');
      await expect(cards).toHaveCount(count);
      const widths = await cards.evaluateAll(rows => rows.map(row => Math.round(row.getBoundingClientRect().width)));
      const all = await page.getByTestId('morning-round-widgets').evaluate(row => Math.round(row.getBoundingClientRect().width));
      expect(widths[0] === all, 'the first one is wide when their number is odd').toBe(count % 2 === 1);
      for (const rest of widths.slice(1)) expect(rest).toBeLessThan(all / 2);
      await capture(page, `widgets-${count}-1440--light`);
    });
  }

  test('a widget that is not measured says why', async ({ page }) => {
    await openReport(page, { widgets: ['grid', 'pass-rate'] });
    await expect(page.getByTestId('report-widget-pass-rate')).toContainText('Not measured');
    await expect(page.getByTestId('report-widget-pass-rate')).toContainText('The nightly run has not finished.');
    await capture(page, 'not-measured-1440--light');
  });

  test('each prepared question shows its answer and its mark without a request', async ({ page }) => {
    const traffic = await openReport(page);
    const before = traffic.requests.length;
    const questions = page.getByTestId('morning-round-prepared-question');
    await expect(page.getByTestId('morning-round-prepared-answer')).toHaveCount(0);
    for (const [index, mark] of ['Proven', 'Derived', 'Unknown'].entries()) {
      await questions.nth(index).click();
      await expect(questions.nth(index)).toHaveAttribute('aria-expanded', 'true');
      const answer = page.getByTestId('morning-round-prepared-answer').nth(index);
      await expect(answer).toContainText(REPORT.questions[index].answer);
      await expect(answer.getByTestId('morning-round-mark')).toHaveText(mark);
    }
    await expect(page.getByTestId('morning-round-prepared-answer').first().getByTestId('morning-round-lane')).toHaveText('In Progress');
    await page.waitForTimeout(300);
    expect(traffic.requests.slice(before), 'a tap sends nothing').toEqual([]);
    await questions.first().click();
    await expect(page.getByTestId('morning-round-prepared-answer')).toHaveCount(2);
  });

  test('a value that is not current any more is named with both values and times', async ({ page }) => {
    await openReport(page, { rounds: { [TODAY]: [written({ ...REPORT, facts: [{ id: 'bugs.open', value: '7' }] })] } });
    const old = page.getByTestId('morning-round-old-figure');
    await expect(old).toContainText('The text is older than the figure');
    await expect(old.getByRole('listitem')).toHaveText('Open bugs: 7 in the text, today, 07:40. 4 now, today, 09:10.');
    await expect(page.getByTestId('morning-round-headline'), 'the text keeps its stored value').toHaveText(/^7 open bugs/);
    await capture(page, 'old-figure-1440--light', true);
  });

  test('while a member writes, the last text stays', async ({ page }) => {
    await openReport(page, { rounds: { [FRIDAY]: [written(LAST)], [TODAY]: [{ ...written(), state: 'running', text: null }] }, runs: null });
    await expect(page.getByTestId('morning-round-running')).toHaveText('Jordan writes a new report. You see the last one until then.');
    await expect(page.getByTestId('morning-round-written')).toHaveText(/^written Friday,? 25 December, 07:40$/);
    await expect(page.getByTestId('morning-round-text')).toBeVisible();
    await expect(page.getByTestId('morning-round-made'), 'hidden without the route').toHaveCount(0);
    await capture(page, 'running-1440--light');
  });

  test('a second run of the day keeps the text of the day', async ({ page }) => {
    await openReport(page, { runs: [again('running', null), RUN] });
    await expect(page.getByTestId('morning-round-running')).toBeVisible();
    await expect(page.getByTestId('morning-round-written')).toHaveText('written today, 07:40');
  });

  test('a failed session has a grey picture, a reason, a time and the last text', async ({ page }) => {
    const failed: RoundEntry = { ...written(), state: 'failed', changedAtUtc: '2026-12-28T06:52:00Z', reason: 'round-text-refused', text: null };
    await openReport(page, { rounds: { [FRIDAY]: [written(LAST)], [TODAY]: [failed] }, runs: null });
    await expect(page.getByTestId('morning-round-failed')).toContainText('No new report');
    await expect(page.getByTestId('morning-round-failed')).toContainText('The text did not pass the check. Stopped today, 07:52.');
    await expect(page.getByTestId('morning-round-face')).toHaveCSS('filter', 'grayscale(1)');
    await expect(page.getByTestId('morning-round-written')).toHaveText(/^written Friday,? 25 December, 07:40$/);
    await expect(page.getByTestId('morning-round-key-figures')).toBeVisible();
  });

  test('a role nobody holds keeps its figures and has no text', async ({ page }) => {
    await openReport(page, { absent: ['quality-lead'] });
    await expect(page.getByTestId('morning-round-name')).toHaveText('Not staffed');
    await expect(page.getByTestId('morning-round-report')).toContainText('Quality lead');
    await expect(page.getByTestId('morning-round-text')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-prepared')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-made')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-key-figures')).toBeVisible();
    await expect(page.getByTestId('morning-round-comparison')).toBeVisible();
    await capture(page, 'not-staffed-1440--light');
  });

  test('without a round today the heading names the day of the last one', async ({ page }) => {
    await openReport(page, { rounds: { [FRIDAY]: [written(LAST)] } });
    await expect(page.getByTestId('morning-round-title')).toHaveText('Round of Friday');
    await expect(page.getByTestId('morning-round-time')).toHaveText(/^Written Friday,? 25 December, 07:40$/);
    await expect(page.getByTestId('morning-round-text')).toBeVisible();
    await capture(page, 'round-of-friday-1440--light');
  });

  test('without any text the sentence of the regular report speaks', async ({ page }) => {
    const traffic = await openReport(page, { rounds: {} });
    await expect(page.getByTestId('morning-round-headline')).toHaveText(TEAM.find(member => member.name === 'Jordan')!.says);
    await expect(page.getByTestId('morning-round-report-date')).toHaveText('reported today, 07:45');
    await expect(page.getByTestId('morning-round-text')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-made')).toHaveCount(0);
    await expect(page.getByTestId('morning-round-widgets')).toBeVisible();
    await capture(page, 'no-text-1440--light');
    expectOnlyListedReads(traffic);
  });

  test('a text without the four parts shows its main sentence and details', async ({ page }) => {
    await openReport(page, { rounds: { [TODAY]: [written({ ...REPORT, report: undefined })] } });
    await expect(page.getByTestId('morning-round-headline')).toHaveText(REPORT.say);
    await expect(page.getByTestId('morning-round-text')).toContainText('Neither has a test.');
    await expect(page.getByTestId('morning-round-text').getByRole('heading')).toHaveCount(0);
  });

  test('a failed read of the texts says so and can be repeated', async ({ page }) => {
    let fails = true;
    await mockRound(page);
    await page.route('**/api/projects/*/morning-round', route => fails ? route.fulfill({ status: 500, body: '' })
      : json(route, { date: TODAY, members: [written()] } satisfies RoundAnswer));
    await openRound(page, address());
    await expect(page.getByTestId('morning-round-texts-failed')).toBeVisible();
    await expect(page.getByTestId('morning-round-headline')).toHaveText(TEAM.find(member => member.name === 'Jordan')!.says);
    fails = false;
    await page.getByTestId('morning-round-texts-failed').getByRole('button').click();
    await expect(page.getByTestId('morning-round-text')).toBeVisible();
    await expect(page.getByTestId('morning-round-texts-failed')).toHaveCount(0);
  });

  test('a member explains an option that says nothing itself', async ({ page }) => {
    const note = { subjectKey: 'FIX-20', optionId: 'no', consequence: 'The release goes out with {f:bugs.open} open bugs.' };
    const rowan = written({ ...REPORT, decisionNotes: [note, { ...note, optionId: 'yes', consequence: 'Never shown.' }] }, 'TMI-1', 'chief-of-staff');
    await mockRound(page);
    await page.route('**/api/projects/*/morning-round', route => json(route, { date: TODAY, members: [rowan] } satisfies RoundAnswer));
    await page.route('**/api/operator/attention/detail', route => json(route, detailOf({ ...route.request().postDataJSON() as Question, title: 'Does it wait?' },
      { options: [{ id: 'yes', label: 'Yes', consequences: 'Work goes on today.' }, { id: 'no', label: 'No' }] })));
    // The title names a release, so the question stands on the page of the release manager; the note is Rowan's.
    await openRound(page, address('release-manager'));
    await expect(page.getByTestId('morning-round-option-note')).toHaveText('Rowan: The release goes out with 4 open bugs.');
    await expect(page.getByTestId('morning-round-decisions')).toContainText('Work goes on today.');
    await expect(page.getByTestId('morning-round-decisions')).not.toContainText('Never shown.');
    await page.getByTestId('morning-round-decisions').scrollIntoViewIfNeeded();
    await capture(page, 'decision-note-1440--light');
  });
});

test.describe('listening to a member', () => {
  test.use(DESKTOP);
  const both = { [TODAY]: [written(), written(REPORT, 'TMI-5', 'review-lead')] };
  const sounds = (traffic: Traffic) => traffic.sent.map(request => request.path).filter(path => path.startsWith('/api/speech/'))
    // The browser may ask for one file in several ranges.
    .filter((path, index, all) => path !== all[index - 1]).map(path => path.split('/').at(-1));

  test('plays from the head and brings the card into view', async ({ page }) => {
    const traffic = await openReport(page);
    const card = page.getByTestId('morning-round-listen-card');
    await expect(card.getByRole('heading')).toHaveText('Listen to Jordan');
    await expect(card).not.toBeInViewport();
    const boxes = await Promise.all(['text', 'listen-card', 'prepared', 'comparison'].map(async id => (await page.getByTestId(`morning-round-${id}`).boundingBox())!));
    const [text, listen, prepared, comparison] = boxes;
    expect(listen.x, 'in the left column').toBe(text.x);
    expect(listen.x).toBeLessThan(comparison.x);
    expect(listen.y).toBeGreaterThanOrEqual(text.y + text.height);
    expect(prepared.y).toBeGreaterThanOrEqual(listen.y + listen.height);

    const button = page.getByTestId('morning-round-listen');
    await expect(button).toHaveText(`Listen ${TIMES}`);
    await expect(card.getByTestId('member-play')).toContainText(TIMES);
    expect(await sounding(page), 'no sound without a click').toBe(0);
    await button.click();
    await expect(card.getByRole('heading', { name: 'Listen to Jordan' })).toBeInViewport();
    await expect(card.getByTestId('round-speaker-name')).toHaveText('Jordan');
    await expect.poll(() => sounding(page)).toBe(1);
    await page.keyboard.press('Tab');
    await expect(card.getByTestId('member-stop'), 'the keyboard goes on at the player').toBeFocused();

    await button.click();
    await expect(card.getByTestId('member-stop'), 'a second click does not stop the report').toBeVisible();
    expect(await sounding(page)).toBe(1);
    expect(sounds(traffic)).toEqual([`${JORDAN}-1`]);
    await card.getByTestId('member-stop').click();
    expect(await sounding(page)).toBe(0);
    expectOnlyListedReads(traffic);
  });

  test('plays from the card, marks each word, and is longer or shorter on request', async ({ page }) => {
    const traffic = await openReport(page, { sound: 2 });
    const card = page.getByTestId('morning-round-listen-card');
    await page.evaluate(() => {
      const words: string[] = [];
      new MutationObserver(() => {
        const word = document.querySelector('[data-now]')?.textContent;
        if (word && words.at(-1) !== word) words.push(word);
      }).observe(document.body, { subtree: true, childList: true, attributes: true });
      Object.assign(window, { words });
    });
    await card.getByTestId('member-play').click();
    // Four parts are planned; after the click this one is the last.
    await card.getByTestId('round-shorter').click();
    await expect(card.getByTestId('member-play')).toBeVisible();
    expect(await page.evaluate(() => (window as unknown as { words: string[] }).words), 'every word once, in order').toEqual(SPOKEN[0].split(' '));
    expect(sounds(traffic)).toEqual([`${JORDAN}-1`]);
    await card.getByTestId('round-more').click();
    await expect(card.getByTestId('round-speaker-text')).toContainText(SPOKEN[1]);
    await expect.poll(() => sounds(traffic)).toEqual([`${JORDAN}-1`, `${JORDAN}-2`]);
  });

  test('stops when the page changes to another member, and when it is left', async ({ page }) => {
    await openReport(page, { rounds: both });
    await page.getByTestId('morning-round-listen').click();
    await expect.poll(() => sounding(page)).toBe(1);
    await page.getByTestId('morning-round-next').click();
    const card = page.getByTestId('morning-round-listen-card');
    await expect(card.getByRole('heading')).toHaveText('Listen to Riley');
    expect(await sounding(page)).toBe(0);
    await expect(card.getByTestId('round-speaker-name')).toHaveCount(0);

    await page.getByTestId('morning-round-listen').click();
    await expect(card.getByTestId('round-speaker-name')).toHaveText('Riley');
    await expect.poll(() => sounding(page)).toBe(1);
    // Quinn has no text, so the player itself goes away.
    await page.getByTestId('morning-round-next').click();
    await expect(page.getByTestId('morning-round-name')).toHaveText('Quinn');
    await expect(card).toHaveCount(0);
    expect(await sounding(page)).toBe(0);

    await page.getByTestId('morning-round-report-of-quality-lead').click();
    await page.getByTestId('morning-round-listen').click();
    await expect.poll(() => sounding(page)).toBe(1);
    await page.getByTestId('morning-round-overview').click();
    await expect(page.getByTestId('morning-round-member-quality-lead')).toHaveCount(0);
    expect(await sounding(page)).toBe(0);
  });

  for (const [state, words] of [
    ['off', 'The spoken round is switched off for this project.'],
    ['no-key', 'Studio has no key for the voice service yet.'],
    ['limit', 'The limit for spoken text is reached.'],
  ] as const) {
    test(`says why nothing plays: ${state}`, async ({ page }) => {
      const traffic = await openReport(page, { spoken: speech(state) });
      const card = page.getByTestId('morning-round-listen-card');
      await expect(card.getByTestId(`round-notice-${state}`)).toContainText(words);
      await expect(card.getByTestId('member-play')).toHaveCount(0);
      await expect(page.getByTestId('morning-round-listen'), 'no button that cannot play').toHaveCount(0);
      await page.getByTestId('morning-round-prepared-question').first().click();
      await expect(page.getByTestId('morning-round-prepared-answer')).toBeVisible();
      await page.getByTestId('morning-round-next').click();
      await expect(page.getByTestId('morning-round-name')).toHaveText('Riley');
      expectOnlyListedReads(traffic);
    });
  }

  for (const [name, rounds] of [
    ['no text', { [TODAY]: [written(REPORT, 'TMI-5', 'review-lead')] }], ['only a text of Friday', { [FRIDAY]: [written(LAST)] }],
  ] as const) {
    test(`a member with ${name} has no player`, async ({ page }) => {
      const traffic = await openReport(page, { rounds });
      await expect(page.getByTestId('morning-round-comparison')).toBeVisible();
      await expect(page.getByTestId('morning-round-listen')).toHaveCount(0);
      await expect(page.getByTestId('morning-round-listen-card')).toHaveCount(0);
      expect(traffic.sent.filter(request => request.path.endsWith('/speech'))).toEqual([]);
    });
  }
});

for (const width of [360, 768, 1024]) {
  test.describe(`at ${width} px`, () => {
    test.use({ viewport: { width, height: 900 }, hasTouch: true });

    test('a full report stays inside the page', async ({ page }) => {
      await openReport(page);
      await page.getByTestId('morning-round-prepared-question').first().click();
      await page.getByTestId('morning-round-listen').click();
      await expect(page.getByTestId('round-speaker-name')).toBeVisible();
      await expectTouchTargets(page, `report ${width} px`);
      await capture(page, `report-full-${width}--light`, true);
    });
  });
}

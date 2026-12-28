import { expect, test, type Page } from '@playwright/test';
import type { CardBrief } from '../../src/app/features/mobile/pages/card/models/card-brief.model';
import { boardTraffic, expectNoHorizontalOverflow, json, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5587: the page of one card `#/m/card/<key>` at 390x844. The backend is
 * mocked; screenshots of every state go to `JOB_RESULTS_DIR/mobile-card/`.
 */

const NOW = new Date('2026-12-27T09:00:00Z');
const capture = phoneCapture('mobile-card');

const RUNNING: CardBrief = {
  at: NOW.toISOString(), timeZone: 'Europe/Berlin', key: 'ALPHA-1', project: 'Agent Studio', title: 'Releases appear under Needs you',
  state: 'in-work', running: true,
  summary: 'A release that waits for you shows up in the list of open questions. One button approves it.',
  steps: [{ step: 'coding', startedAt: '2026-12-27T08:36:00Z', endedAt: null }],
  waitsFor: [], pictures: [], pictureCount: 0, unavailable: [],
};
const FINISHED: CardBrief = {
  ...RUNNING, key: 'ALPHA-2', title: 'The price page loads its pictures only when somebody scrolls to them', project: 'Website',
  state: 'live', running: false, summary: 'The price page was slow on phones. Pictures now load when they come into view.',
  steps: [
    { step: 'coding', startedAt: '2026-12-26T07:10:00Z', endedAt: '2026-12-26T08:25:00Z' },
    { step: 'review', startedAt: '2026-12-26T08:25:00Z', endedAt: '2026-12-26T09:02:00Z' },
    { step: 'merge', startedAt: null, endedAt: '2026-12-26T09:06:00Z' },
    { step: 'finished', startedAt: null, endedAt: '2026-12-26T09:40:00Z' },
  ],
  result: 'The page opens in one second instead of four. The layout does not jump while pictures load.',
  pictures: ['/api/tasks/ALPHA-2/results/phone.png?project=PROJ-1', '/api/tasks/ALPHA-2/results/desktop.png?project=PROJ-1'], pictureCount: 4,
  version: { name: '0.42.0', liveSince: '2026-12-26T17:20:00Z' },
};
const STUCK: CardBrief = {
  ...RUNNING, key: 'ALPHA-3', title: 'Move the search to the new server', state: 'stuck', running: false,
  summary: 'The search moves to the second server, so the first one has room again.',
  steps: [
    { step: 'coding', startedAt: '2026-12-26T21:00:00Z', endedAt: '2026-12-26T22:10:00Z' },
    { step: 'review', startedAt: '2026-12-26T22:10:00Z', endedAt: '2026-12-26T22:40:00Z' },
  ],
};
const ASKED: CardBrief = {
  ...RUNNING, key: 'ALPHA-4', title: 'Choose who may start a release', state: 'not-started', running: false, summary: null, steps: [],
  waitsFor: [{ key: 'ALPHA-1', title: RUNNING.title, state: 'in-work' }, { key: null, title: null, state: null }],
};
const QUESTION = {
  occurrenceId: 'q-4', subjectKind: 'card', subjectKey: 'ALPHA-4', group: 'questions', title: 'Who may start a release?',
  shortText: 'You alone, or every member of the team?', waitingSince: '2026-12-27T07:00:00Z', project: 'PROJ-1', projectName: 'Agent Studio', cardKey: 'ALPHA-4',
};
const PICTURE = `<svg xmlns="http://www.w3.org/2000/svg" width="780" height="520"><rect width="780" height="520" fill="#dfe7f3"/>
  <rect x="40" y="40" width="420" height="36" rx="6" fill="#33507a"/><rect x="40" y="120" width="330" height="300" rx="10" fill="#fff"/>
  <rect x="410" y="120" width="330" height="300" rx="10" fill="#fff"/></svg>`;

interface Studio {
  boot: Awaited<ReturnType<typeof mockBackend>>;
  /** Answers by key; a number is a status without a body. */
  cards: Record<string, CardBrief | number>;
}

async function studio(page: Page, theme: 'light' | 'dark' = 'light'): Promise<Studio> {
  await page.clock.install({ time: NOW });
  await setTheme(page, theme);
  const boot = await mockBackend(page);
  const cards: Studio['cards'] = Object.fromEntries([RUNNING, FINISHED, STUCK, ASKED].map(card => [card.key, card]));
  await page.route('**/api/operator/cards/*/brief', route => {
    const answer = cards[decodeURIComponent(new URL(route.request().url()).pathname.split('/')[4])] ?? 404;
    return typeof answer === 'number' ? route.fulfill({ status: answer, body: '' }) : json(route, answer);
  });
  await page.route('**/api/operator/attention/brief', route => json(route,
    { counts: { questions: 1, accept: 0, stuck: 0 }, items: [QUESTION], unread: 0 }));
  await page.route('**/api/tasks/*/results/**', route => route.fulfill({ contentType: 'image/svg+xml', body: PICTURE }));
  await page.route('**/api/operator/now', route => json(route, {
    at: NOW.toISOString(), timeZone: 'Europe/Berlin', health: { state: 'good', problems: [] },
    counts: { running: 1, waiting: 0, inReview: 0, finishedToday: 0 }, days: [], version: null, subscriptions: [], unavailable: [],
    running: [{ key: 'ALPHA-1', title: RUNNING.title, project: 'Agent Studio', step: 'coding', minutes: 24, summary: RUNNING.summary, steps: RUNNING.steps }],
  }));
  return { boot, cards };
}

const title = (page: Page) => page.getByTestId('mobile-page-title');
const state = (page: Page) => page.locator('header').getByTestId('mobile-card-state');
const steps = (page: Page) => page.getByTestId('mobile-card-steps').locator('.m-row');

async function expectCalm(page: Page, { boot }: Studio, label: string): Promise<void> {
  await expectNoHorizontalOverflow(page, label, 'app-mobile-pictures');
  const small = await page.getByTestId('mobile-page-card').locator('a:not(app-mobile-pictures a), button').evaluateAll(targets => targets
    // The hit area of a row link is its whole row.
    .map(target => ({ text: target.textContent?.trim(), height: (target.closest('.m-open') ?? target).getBoundingClientRect().height }))
    .filter(target => target.height < 48));
  expect(small, `${label}: touch targets are at least 48 px high`).toEqual([]);
  expect(boardTraffic(boot), `${label}: no board and no task list`).toEqual([]);
  expect(boot.errors, label).toEqual([]);
}

test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

test('a running card shows what it is about, how far it is and what comes next', async ({ page }) => {
  const backend = await studio(page);
  await page.goto('/#/tasks/ALPHA-1');
  await expect(page).toHaveURL(/#\/m\/card\/ALPHA-1$/);
  await expect(title(page)).toHaveText(RUNNING.title);
  await expect(page.getByTestId('mobile-page-card')).toContainText('Agent Studio');
  await expect(state(page)).toHaveText(/In work\s*Updated just now\./);
  await expect(page.getByTestId('mobile-card-summary')).toHaveText(RUNNING.summary!);
  await expect(steps(page)).toHaveText([/Coding\s*Runs since 09:36/, /Review\s*Comes next/, /Merge\s*Comes next/, /Finished\s*Comes next/]);
  for (const absent of ['question', 'waits', 'result', 'pictures', 'version']) await expect(page.getByTestId(`mobile-card-${absent}`)).toHaveCount(0);
  await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
  await expectCalm(page, backend, 'running');

  // The page follows the card, and a failed read keeps the last answer with its age.
  backend.cards['ALPHA-1'] = { ...RUNNING, state: 'in-review', running: false,
    steps: [{ step: 'coding', startedAt: '2026-12-27T08:36:00Z', endedAt: '2026-12-27T09:00:00Z' }] };
  await page.clock.runFor(20_000);
  await expect(state(page)).toContainText('In review');
  await expect(steps(page).first()).toHaveText(/09:36 to 10:00/);
  backend.cards['ALPHA-1'] = 503;
  for (let read = 0; read < 7; read++) await page.clock.runFor(20_000);
  await expect(state(page)).toHaveText(/In review\s*Could not refresh\.\s*This is from 2 minutes ago\./);
});

test('a finished card shows its result, its pictures and its version', async ({ page }) => {
  const backend = await studio(page);
  await page.goto('/#/tasks/ALPHA-2/runs');
  await expect(page).toHaveURL(/#\/m\/card\/ALPHA-2$/);
  await expect(state(page)).toContainText('Live');
  await expect(steps(page)).toHaveText([/Coding\s*Saturday, 08:10 to 09:25/, /Review/, /Merge\s*Done on Saturday, 10:06/, /Finished\s*Done on Saturday, 10:40/]);
  await expect(page.getByTestId('mobile-card-result')).toHaveText(FINISHED.result!);
  const pictures = page.getByTestId('mobile-card-pictures').locator('img');
  await expect(pictures).toHaveCount(2);
  await pictures.first().scrollIntoViewIfNeeded();
  await expect.poll(() => pictures.first().evaluate((image: HTMLImageElement) => image.naturalWidth)).toBeGreaterThan(0);
  await expect(page.getByTestId('mobile-page-card')).toContainText('And 2 more pictures in the full Studio.');
  await expect(page.getByTestId('mobile-card-version')).toHaveText(/Version 0\.42\.0\s*Live since Saturday, 18:20/);
  await expectCalm(page, backend, 'finished');

  await page.getByTestId('mobile-card-full-studio').tap();
  await expect(page).toHaveURL(/#\/tasks\/ALPHA-2/);
  await expect(page.getByTestId('app-shell')).toBeVisible();
  await expect(page.getByTestId('mobile-root')).toHaveCount(0);
  // The tab stays with the full Studio, also after a reload.
  await page.reload();
  await expect(page.getByTestId('app-shell')).toBeVisible();
  await expect(page).toHaveURL(/#\/tasks\/ALPHA-2/);
});

test('parts that could not be read are named and not guessed', async ({ page }) => {
  const backend = await studio(page);
  backend.cards['ALPHA-3'] = { ...STUCK, steps: [], unavailable: ['steps', 'waitsFor'] };
  await page.goto('/#/tasks/ALPHA-3');
  await expect(page.getByTestId('mobile-card-steps-missing')).toHaveText('Not available right now.');
  await expect(page.getByTestId('mobile-page-card')).not.toContainText('Comes next');
  await expect(page.getByTestId('mobile-page-card')).toContainText(/Waits for\s*Not available right now\./);
  await expectCalm(page, backend, 'parts missing');
});

test('a stuck card says so', async ({ page }) => {
  const backend = await studio(page);
  await page.goto('/#/tasks/ALPHA-3');
  await expect(state(page)).toContainText('Stuck');
  await expect(steps(page).nth(1)).toHaveText(/Review\s*Saturday, 23:10 to 23:40/);
  await expect(steps(page).nth(2)).toHaveText(/Merge\s*Comes next/);
  await expectCalm(page, backend, 'stuck');
});

test('an open question comes first and opens on Decide; other cards are one tap away', async ({ page }) => {
  const backend = await studio(page);
  await page.goto('/#/tasks/ALPHA-4');
  await expect(state(page)).toContainText('Waits for you');
  const question = page.getByTestId('mobile-card-question');
  await expect(question).toContainText('This needs you');
  await expect(question).toContainText('Who may start a release?');
  await expect(page.getByTestId('mobile-card-summary')).toHaveText('This card has no short version yet.');
  expect((await question.boundingBox())!.y).toBeLessThan((await page.getByTestId('mobile-card-summary').boundingBox())!.y);
  const waits = page.getByTestId('mobile-card-waits').locator('.m-row');
  await expect(waits).toHaveText([/Releases appear under Needs you\s*In work/, /A card that you cannot open\./]);
  await expectCalm(page, backend, 'open question');

  await waits.first().getByRole('link').tap();
  await expect(title(page)).toHaveText(RUNNING.title);
  await page.getByTestId('mobile-page-back').tap();
  await expect(title(page)).toHaveText(ASKED.title);
  await page.getByTestId('mobile-card-answer').tap();
  await expect(page).toHaveURL(/#\/m\/decide\/q-4$/);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/card\/ALPHA-4$/);
  await expect(title(page)).toHaveText(ASKED.title);
});

test('an unknown card and a card without permission are one sentence', async ({ page }) => {
  const backend = await studio(page);
  backend.cards['BETA-1'] = 403;
  for (const key of ['ALPHA-99', 'BETA-1']) {
    await page.goto(`/#/tasks/${key}`);
    await expect(page).toHaveURL(new RegExp(`#/m/card/${key}$`));
    await expect(page.getByTestId('mobile-state-empty')).toHaveText('This card does not exist, or you may not open it.');
    await expect(page.getByTestId('mobile-state-error')).toHaveCount(0);
    await expectCalm(page, backend, key);
  }
});

test('Back leads to Now from its row and its sheet, and to the start page after a link in a chat', async ({ page }) => {
  const backend = await studio(page);
  await page.goto('/#/m/now');
  await page.getByTestId('mobile-now-card-page').tap();
  await expect(page).toHaveURL(/#\/m\/card\/ALPHA-1$/);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/now$/);

  await page.getByTestId('mobile-now-card').tap();
  await page.getByTestId('mobile-now-open-page').tap();
  await expect(title(page)).toHaveText(RUNNING.title);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/now$/);
  await expect(page.getByTestId('mobile-now-sheet')).toHaveCount(0);

  // A chat opens the link in a new tab, so there is nothing inside the app to return to.
  const chat = await page.context().newPage();
  const second = await studio(chat);
  await chat.goto('/#/tasks/ALPHA-1');
  await expect(title(chat)).toHaveText(RUNNING.title);
  await chat.getByTestId('mobile-page-back').tap();
  await expect(chat).toHaveURL(/#\/m\/today$/);

  // The row of Decide names the card, too.
  await chat.getByTestId('mobile-tab-decide').tap();
  await chat.getByTestId('decide-item-card').tap();
  await expect(title(chat)).toHaveText(ASKED.title);
  await chat.getByTestId('mobile-page-back').tap();
  await expect(chat).toHaveURL(/#\/m\/decide$/);
  expect([...boardTraffic(backend.boot), ...boardTraffic(second.boot)]).toEqual([]);
  expect([...backend.boot.errors, ...second.boot.errors]).toEqual([]);
});

for (const theme of ['light', 'dark'] as const) {
  test(`screenshots of every state in ${theme}`, async ({ page }) => {
    const backend = await studio(page, theme);
    backend.cards['BETA-1'] = 500;
    const scroller = page.getByTestId('mobile-scroll');
    const states = { running: 'ALPHA-1', finished: 'ALPHA-2', stuck: 'ALPHA-3', question: 'ALPHA-4', unknown: 'ALPHA-99', error: 'BETA-1' };
    for (const [name, key] of Object.entries(states)) {
      await page.goto(`/#/m/card/${key}`);
      await expect(page.getByTestId('mobile-state-loading')).toHaveCount(0);
      const card = backend.cards[key];
      await expect(title(page)).toHaveText(typeof card === 'object' ? card.title : 'Card');
      await capture(page, `${name}--${theme}`);
      if (name !== 'finished' && name !== 'question') continue;
      await scroller.evaluate(element => element.scrollTo(0, element.scrollHeight));
      if (name === 'finished') await expect.poll(() => page.getByTestId('mobile-card-pictures').locator('img').first()
        .evaluate((image: HTMLImageElement) => image.naturalWidth)).toBeGreaterThan(0);
      await capture(page, `${name}-end--${theme}`);
    }
    backend.cards['ALPHA-1'] = 503;
    await page.goto('/#/m/card/ALPHA-1');
    await expect(state(page)).toContainText('Could not refresh.');
    await capture(page, `refresh-failed--${theme}`);
    await page.goto('/#/m/decide');
    await expect(page.getByTestId('decide-item-card')).toBeVisible();
    await capture(page, `decide-row--${theme}`);
    await page.goto('/#/m/now');
    await expect(page.getByTestId('mobile-now-card')).toBeVisible();
    await page.getByTestId('mobile-now-running').scrollIntoViewIfNeeded();
    await capture(page, `now-row--${theme}`);
    await page.getByTestId('mobile-now-card').tap();
    await expect(page.getByTestId('mobile-now-open-page')).toBeVisible();
    await capture(page, `now-sheet--${theme}`);
    expect(boardTraffic(backend.boot)).toEqual([]);
    expect(backend.boot.errors).toEqual([]);
  });
}

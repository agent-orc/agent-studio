import { expect, test, type Page } from '@playwright/test';
import { PHONES, expectFixedHeadingFits, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { silence, sounding, trackSound } from '../helpers/round-sound';

/**
 * AGT-5594: the podcast of the phone view at 390x844: the block on Today, the
 * episodes `#/m/listen`, one episode, the player above the menu, an answer
 * during an episode, and the costs in the menu. The backend is mocked; the
 * sound is a silent file of the real browser player.
 *
 * Screenshots of every state in light and dark go to `JOB_RESULTS_DIR/mobile-listen/`.
 */

const capture = phoneCapture('mobile-listen');
/** A Monday. */
const NOW = new Date('2026-12-28T09:00:00Z');
const UPDATE = '2026-12-28-update';
const DECISIONS = '2026-12-28-decisions';
const QUESTION = 'decision-card.opened|PROJ-1|FIX-1';
const API = '/api/operator/daily-update/episodes';

const NOA = { role: 'chief-of-staff', name: 'Noa' };
const ROWAN = { role: 'release-manager', name: 'Rowan' };
const KIM = { role: 'review-lead', name: 'Kim' };
const LEE = { role: 'deployment-hosting', name: 'Lee' };

type Sound = 'ready' | 'off' | 'no-key' | 'limit' | 'preparing' | 'none';
interface Chapter { kind: string; title: string; speaker: typeof NOA; text: string; seconds: number | null; soundUrl: string | null; occurrenceId: string | null }

const chapter = (id: string, index: number, kind: string, title: string, speaker: typeof NOA, text: string, occurrenceId: string | null = null): Chapter =>
  ({ kind, title, speaker, text, seconds: 23, soundUrl: `${API}/${id}/chapters/${index}/sound`, occurrenceId });
const SAID = 'The team asks: “When should the websites move?” One card waits for your answer. You can choose “This Friday” or “Next Friday”. The recommendation is “This Friday”.';
const CHAPTERS: Record<string, Chapter[]> = {
  [UPDATE]: [
    chapter(UPDATE, 0, 'situation', 'The situation', NOA, 'Hello. This is your update for Monday. Yesterday 5 cards were finished. In your projects 1 decision waits for you.'),
    chapter(UPDATE, 1, 'news', 'Version 96 is live', ROWAN, 'Version 96 has been live since Sunday. A step of the goal “A new version every day” is finished: “The check takes 34 minutes”.'),
    chapter(UPDATE, 2, 'question', 'When should the websites move?', KIM, SAID, QUESTION),
    chapter(UPDATE, 3, 'running', 'What runs without you', LEE, 'At the time of this update 3 cards are in work. Your running goal is on track. You can leave the rest to us.'),
  ],
  [DECISIONS]: [chapter(DECISIONS, 0, 'question', 'When should the websites move?', KIM, SAID, QUESTION)],
};
const episode = (id: string, date: string, writtenAt: string, sound: Sound) => ({
  id, kind: id.endsWith('update') ? 'update' : 'decisions', date, writtenAt, questions: 1, sound,
  seconds: sound === 'ready' ? (CHAPTERS[id] ?? CHAPTERS[UPDATE]).length * 23 : null,
  chapters: (CHAPTERS[id] ?? CHAPTERS[UPDATE]).map(({ kind }) => kind), speakers: id.endsWith('update') ? [NOA, ROWAN, KIM, LEE] : [KIM],
});

const ITEM = {
  occurrenceId: QUESTION, subjectKind: 'card', subjectKey: 'FIX-1', cardKey: 'FIX-1', group: 'questions', title: 'When should the websites move?',
  shortText: 'The move needs one day of preparation.', waitingSince: '2026-12-26T07:00:00Z', project: 'PROJ-1', projectName: 'Fixture Project', heldCards: 1, choices: 2,
};
const known = <T>(value: T) => ({ state: 'known', value });
const unavailable = { state: 'unavailable' };
const DETAIL = {
  occurrenceId: QUESTION, subjectKind: 'card', subjectKey: 'FIX-1', project: 'PROJ-1', revision: 'r1', title: ITEM.title, shortText: ITEM.shortText,
  owner: { label: 'Card', href: '/api/tasks/FIX-1?project=PROJ-1' }, question: ITEM.title, requester: known('Release team'), whyNow: 'The decision is open.',
  whatWaits: known([]), noAnswerOutcome: known('The websites stay where they are.'), noAnswerAt: unavailable, safeChoice: unavailable, evidence: [],
  recordedChoice: unavailable, decisionId: null, cardRevision: 'card-r1', requiredDecider: 'owner', dueState: 'unscheduled', acceptsOwnAnswer: true,
  options: [{ id: 'this', label: 'This Friday', consequences: 'The move starts in four days.' }, { id: 'next', label: 'Next Friday', consequences: 'The move starts in January.' }],
  recommendation: known({ optionId: 'this', reason: known('The preparation is finished.'), provenance: { label: 'Source', href: '/api/operator/attention' } }),
  permittedActions: [{ id: 'decide', owner: { label: 'Source', href: '/api/operator/attention' }, requiresReason: false }],
};

interface Backend {
  sound: Sound;
  /** No episode was written yet. */
  empty: boolean;
  usedUsd: number;
  waiting: boolean;
  /** The next answers are refused. */
  broken: boolean;
  answers: unknown[];
  sounds: string[];
  errors: string[];
}

async function start(page: Page, change: Partial<Backend> = {}): Promise<Backend> {
  const boot = await mockBackend(page);
  const backend: Backend = { sound: 'ready', empty: false, usedUsd: 0.42, waiting: true, broken: false, answers: [], sounds: [], errors: boot.errors, ...change };
  await page.route('**/api/workspace/speech', route => json(route, { keyStored: true, month: '2026-12', monthlyLimitUsd: 5, usedUsd: backend.usedUsd, calculated: true }));
  const list = () => backend.empty ? [] : [
    episode(UPDATE, '2026-12-28', '2026-12-28T06:45:00Z', backend.sound), episode(DECISIONS, '2026-12-28', '2026-12-28T06:45:00Z', backend.sound),
    episode('2026-12-27-update', '2026-12-27', '2026-12-27T06:45:00Z', 'ready'), episode('2026-12-26-update', '2026-12-26', '2026-12-26T06:45:00Z', 'none'),
  ];
  await page.route(`**${API}`, route => json(route, { episodes: list(), next: '2026-12-29T06:45:00Z' }));
  await page.route(`**${API}/*`, route => {
    const id = route.request().url().split('/').pop()!;
    const found = list().find(entry => entry.id === id);
    if (!found || !CHAPTERS[id]) return route.fulfill({ status: 404, json: { errorCode: 'not-found' } });
    return json(route, { episode: found, chapters: CHAPTERS[id].map(entry => backend.sound === 'ready' ? entry : { ...entry, seconds: null, soundUrl: null }) });
  });
  await page.route(`**${API}/*/chapters/*/sound`, route => {
    backend.sounds.push(new URL(route.request().url()).pathname);
    // The browser moves inside a sound only when the server answers parts of it, as the Studio does.
    const file = silence(23);
    const from = Number(/bytes=(\d+)-/.exec(route.request().headers()['range'] ?? '')?.[1] ?? 0);
    return route.fulfill({ status: 206, contentType: 'audio/wav', body: file.subarray(from),
      headers: { 'Accept-Ranges': 'bytes', 'Content-Range': `bytes ${from}-${file.length - 1}/${file.length}` } });
  });
  await page.route('**/api/operator/attention/brief', route => json(route,
    { counts: { questions: backend.waiting ? 1 : 0, accept: 0, stuck: 0 }, items: backend.waiting ? [ITEM] : [], unread: 0 }));
  await page.route('**/api/operator/attention/detail', route => backend.waiting ? json(route, DETAIL) : route.fulfill({ status: 404, json: null }));
  await page.route(/\/api\/tasks\/FIX-1\/decision(\?|$)/, route => {
    if (backend.broken) return route.fulfill({ status: 500, json: { error: 'broken' } });
    backend.answers.push(route.request().postDataJSON());
    backend.waiting = false;
    return json(route, { decision: { status: 'decided', chosenOptionId: 'this' }, targetState: '9' });
  });
  await trackSound(page);
  return backend;
}

const player = (page: Page) => page.getByTestId('mobile-player');
const time = (page: Page) => page.getByTestId('mobile-player-time');

/** Moves the sound close to its end, so a chapter does not take 23 seconds. */
async function skipToEnd(page: Page): Promise<void> {
  await expect.poll(() => page.evaluate(() => (window as unknown as { heard: HTMLAudioElement[] }).heard.at(-1)!.readyState)).toBeGreaterThan(1);
  await page.evaluate(() => { const sound = (window as unknown as { heard: HTMLAudioElement[] }).heard.at(-1)!; sound.currentTime = sound.duration - 0.3; });
}

/** The player creates its sound outside the document; the spec keeps hold of it. */
async function keepSounds(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const heard: HTMLAudioElement[] = [];
    const Original = window.Audio;
    window.Audio = class extends Original { constructor(source?: string) { super(source); heard.push(this); } };
    Object.assign(window, { heard });
  });
}

async function expectFits(page: Page, label: string): Promise<void> {
  await expectNoHorizontalOverflow(page, label);
  const small = await page.locator('.m-app button:visible, .m-app a.btn:visible, .m-app a.m-link:visible, .m-app a.m-row:visible').evaluateAll(elements => elements
    .filter(element => { const box = element.getBoundingClientRect(); return (box.height < 47.5 || box.width < 47.5) && !element.matches('.m-sheet-backdrop, .segmented__option'); })
    .map(element => { const box = element.getBoundingClientRect(); return `${element.getAttribute('data-testid') ?? element.textContent} ${Math.round(box.width)}x${Math.round(box.height)}`; }));
  expect(small, `${label}: touch targets`).toEqual([]);
  expect(await page.locator('.m-app').innerText(), `${label}: simple text`).not.toMatch(/FIX-\d|\*\*|PROJ-\d|[0-9]-ready|\d{4}-\d{2}-\d{2}/);
}

/** One test, in one theme per run, so every state has its picture in both. */
const themes = ['light', 'dark'] as const;

test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', timezoneId: 'UTC' });
test.beforeEach(async ({ page }) => {
  await keepSounds(page);
  await page.clock.setFixedTime(NOW);
});

test('a 120-character word fits the listen heading at both phone widths', async ({ page }) => {
  await start(page);
  await load(page, `/#/m/listen/${UPDATE}`);
  await expectFixedHeadingFits(page.getByTestId('mobile-page-title'));
});

for (const theme of themes) {
  test(`Today plays the update, and the player stays while the page changes (${theme})`, async ({ page }) => {
    const backend = await start(page);
    await setTheme(page, theme);
    await load(page, '/#/m/today');
    const block = page.getByTestId('today-listen');
    await expect(block).toContainText('Your update for Monday');
    await expect(block).toContainText('2 min · 1 question');
    await expect(player(page)).toHaveCount(0);
    expect(backend.sounds, 'no sound is loaded or starts by itself').toEqual([]);
    await expectFits(page, 'today');
    await capture(page, `today-${theme}`);

    await page.getByTestId('today-listen-play').tap();
    await expect(player(page)).toHaveAttribute('data-phase', 'playing');
    await expect(page.getByTestId('mobile-player-title')).toHaveText('The situation');
    await expect.poll(() => sounding(page)).toBe(1);
    await expect(time(page)).not.toHaveText('0:00 of 0:23');
    await expectFits(page, 'today with the player');
    await capture(page, `today-playing-${theme}`);

    // The menu stays below the player, and another page does not stop the sound.
    await page.getByTestId('mobile-tab-team').tap();
    await expect(page.getByTestId('mobile-page-team')).toBeVisible();
    expect(await sounding(page)).toBe(1);
    const [bar, tabs] = await Promise.all([player(page).boundingBox(), page.getByTestId('mobile-tabs').boundingBox()]);
    expect(Math.abs(bar!.y + bar!.height - tabs!.y)).toBeLessThan(1);
    await capture(page, `team-playing-${theme}`);

    await page.getByTestId('mobile-player-toggle').tap();
    await expect(player(page)).toHaveAttribute('data-phase', 'paused');
    expect(await sounding(page)).toBe(0);
    await page.getByTestId('mobile-player-toggle').tap();
    await expect(player(page)).toHaveAttribute('data-phase', 'playing');

    // Chapter change, speed, 15 seconds back.
    await page.getByTestId('mobile-player-next').tap();
    await expect(page.getByTestId('mobile-player-title')).toHaveText('Version 96 is live');
    await page.getByTestId('mobile-player-speed').tap();
    await expect(page.getByTestId('mobile-player-speed')).toHaveText('1.25×');
    await skipToEnd(page);
    await page.getByTestId('mobile-player-back').tap();
    await expect(time(page)).toHaveText(/^0:0\d of 0:23$/);
    await page.getByTestId('mobile-player-title').tap();
    await expect(page.getByTestId('mobile-page-episode')).toBeVisible();
    await page.getByTestId('mobile-player-close').tap();
    await expect(player(page)).toHaveCount(0);
    expect(await sounding(page)).toBe(0);
    expect(backend.errors).toEqual([]);
  });

  test(`the episodes, one episode, and an answer during it (${theme})`, async ({ page }) => {
    const backend = await start(page);
    await setTheme(page, theme);
    await load(page, '/#/m/listen');
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Listen');
    await expect(page.locator('.m-list .m-row h3')).toHaveText(['Your update for Monday', 'One decision to listen to', 'Your update for Sunday', 'Your update for Saturday']);
    await expect(page.locator('.m-list .m-meta')).toHaveText(['Today, 06:45 · 2 min · 1 question', 'Today, 06:45 · 23 sec · 1 question',
      'Yesterday, 06:45 · 2 min · 1 question', 'Saturday, 06:45 · Text only · 1 question']);
    await expect(page.getByTestId('listen-next')).toContainText('Tomorrow, 06:45');
    await expectFits(page, 'list');
    await capture(page, `list-${theme}`);

    await page.getByTestId(`listen-episode-${UPDATE}`).tap();
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Your update for Monday');
    await expect(page.getByTestId('episode-speakers').locator('.m-face')).toHaveCount(4);
    await expect(page.getByTestId('episode-sound')).toHaveCount(0);
    await expect(page.getByTestId('episode-chapter-2')).toContainText('With a question for you');
    await expect(page.getByTestId('episode-text-1')).toContainText('Version 96 has been live since Sunday.');
    await expectFits(page, 'episode');
    await capture(page, `episode-${theme}`);

    await page.getByTestId('episode-chapter-2').tap();
    await expect(page.locator('.m-face.speaks')).toHaveCount(1);
    await expect(page.getByTestId('episode-listen')).toHaveCount(0);
    await expectFits(page, 'episode playing');
    await capture(page, `episode-playing-${theme}`);
    await skipToEnd(page);
    await expect(player(page)).toHaveAttribute('data-phase', 'question');
    await expect(page.getByTestId('listen-option-this')).toHaveText('This Friday');
    expect(await sounding(page)).toBe(0);
    await expectFits(page, 'question');
    await capture(page, `question-${theme}`);

    // A tap can be taken back, and nothing was sent.
    await page.getByTestId('listen-option-next').tap();
    await expect(page.getByTestId('mobile-undo')).toContainText('You chose “Next Friday”');
    const [undo, bar] = await Promise.all([page.getByTestId('mobile-undo').boundingBox(), player(page).boundingBox()]);
    expect(undo!.y, 'Undo stands in the player').toBeGreaterThan(bar!.y);
    await expectFits(page, 'undo');
    await capture(page, `question-undo-${theme}`);
    await page.getByTestId('mobile-undo-button').tap();
    await page.getByTestId('listen-option-this').tap();
    expect(backend.answers).toEqual([]);
    await expect(page.getByTestId('mobile-player-title'), 'the episode goes on after the answer').toHaveText('What runs without you', { timeout: 8000 });
    expect(backend.answers).toEqual([expect.objectContaining({ optionId: 'this' })]);
    await skipToEnd(page);
    await expect(player(page), 'the bar goes after the last chapter').toHaveCount(0);
    expect(backend.errors).toEqual([]);
  });

  test(`an answer that is not taken stays visible (${theme})`, async ({ page }) => {
    const backend = await start(page, { broken: true });
    await setTheme(page, theme);
    await load(page, `/#/m/listen/${DECISIONS}`);
    await expect(page.getByTestId('mobile-page-title')).toHaveText('One decision to listen to');
    await page.getByTestId('episode-listen').tap();
    await skipToEnd(page);
    await page.getByTestId('listen-option-this').tap();
    await expect(page.getByTestId('listen-problem')).toBeVisible({ timeout: 8000 });
    await expect(page.getByTestId('listen-option-this'), 'the choices stay for another try').toBeEnabled();
    await expectFits(page, 'not sent');
    await capture(page, `question-not-sent-${theme}`);
    await page.getByTestId('listen-open-question').tap();
    await expect(page.getByTestId('decide-title')).toHaveText('When should the websites move?');
    await page.getByTestId('listen-later').tap();
    await expect(player(page)).toHaveCount(0);
    expect(backend.answers).toEqual([]);
  });

  test(`an episode without sound is text and says why (${theme})`, async ({ page }) => {
    const backend = await start(page, { sound: 'off' });
    await setTheme(page, theme);
    const states: [Sound, string][] = [['off', 'Text only'], ['no-key', 'Text only'], ['limit', 'Monthly limit reached'], ['preparing', 'Sound is on its way']];
    for (const [sound, label] of states) {
      backend.sound = sound;
      await load(page, `/#/m/listen/${UPDATE}`);
      await expect(page.getByTestId('episode-sound')).toContainText(label);
      await expect(page.getByTestId('episode-listen')).toHaveCount(0);
      await expect(page.getByTestId('episode-text-0')).toContainText('Yesterday 5 cards were finished.');
      await expectFits(page, sound);
      await capture(page, `episode-${sound}-${theme}`);
    }
    await page.getByTestId('episode-chapter-2').tap();
    await expect(page.getByTestId('episode-text-2')).toBeInViewport();
    await expect(player(page)).toHaveCount(0);
    await page.getByTestId('episode-question-2').tap();
    await expect(page.getByTestId('decide-title')).toHaveText('When should the websites move?');

    backend.sound = 'off';
    await load(page, '/#/m/today');
    await expect(page.getByTestId('today-listen')).toContainText('Text only · 1 question');
    await page.getByTestId('today-listen').scrollIntoViewIfNeeded();
    await capture(page, `today-text-only-${theme}`);
    await page.getByTestId('today-listen-play').tap();
    await expect(page.getByTestId('mobile-page-episode')).toBeVisible();
    expect(backend.sounds).toEqual([]);
    expect(backend.errors).toEqual([]);
  });

  test(`no episode, one that is gone, and the costs in the menu (${theme})`, async ({ page }) => {
    const backend = await start(page, { empty: true });
    await setTheme(page, theme);
    await load(page, '/#/m/listen');
    await expect(page.getByTestId('mobile-state-empty')).toHaveText('There is no update yet.');
    await expect(page.getByTestId('listen-next')).toBeVisible();
    await expectFits(page, 'empty');
    await capture(page, `list-empty-${theme}`);
    await load(page, '/#/m/listen/2026-12-20-update');
    await expect(page.getByTestId('mobile-state-empty')).toHaveText('This update is not here any more.');
    await capture(page, `episode-gone-${theme}`);
    await page.getByTestId('episode-all').tap();
    await expect(page.getByTestId('mobile-page-listen')).toBeVisible();
    await load(page, '/#/m/today');
    await expect(page.getByTestId('today-operations')).toBeVisible();
    await expect(page.getByTestId('today-listen')).toHaveCount(0);

    await page.getByTestId('mobile-menu-button').tap();
    await expect(page.getByTestId('mobile-speech-costs-amount')).toHaveText('$0.42 of $5.00');
    await expectFits(page, 'menu');
    await capture(page, `menu-costs-${theme}`);
    backend.usedUsd = 5.01;
    await load(page, '/#/m/today');
    await page.getByTestId('mobile-menu-button').tap();
    await expect(page.getByTestId('mobile-speech-costs')).toContainText('The limit is reached.');
    await capture(page, `menu-limit-${theme}`);
    expect(backend.errors).toEqual([]);
  });
}

test('the lock screen names the chapter and controls the sound', async ({ page }) => {
  await page.addInitScript(() => {
    const handlers: Record<string, (() => void) | null> = {};
    const set = navigator.mediaSession.setActionHandler.bind(navigator.mediaSession);
    navigator.mediaSession.setActionHandler = (action, handler) => { handlers[action] = handler as (() => void) | null; set(action, handler); };
    Object.assign(window, { lockScreen: handlers });
  });
  await start(page);
  await load(page, `/#/m/listen/${UPDATE}`);
  await page.getByTestId('episode-listen').tap();
  await expect(player(page)).toHaveAttribute('data-phase', 'playing');
  const press = (action: string) => page.evaluate(name => (window as unknown as { lockScreen: Record<string, () => void> }).lockScreen[name](), action);
  expect(await page.evaluate(() => ({ title: navigator.mediaSession.metadata?.title, artist: navigator.mediaSession.metadata?.artist })))
    .toEqual({ title: 'The situation', artist: 'Noa' });
  await press('pause');
  await expect(player(page)).toHaveAttribute('data-phase', 'paused');
  await press('play');
  await expect(player(page)).toHaveAttribute('data-phase', 'playing');
  await press('nexttrack');
  await expect(page.getByTestId('mobile-player-title')).toHaveText('Version 96 is live');
});

test('the last list stays readable without the server and names its age', async ({ page }) => {
  await start(page);
  await load(page, `/#/m/listen/${UPDATE}`);
  await expect(page.getByTestId('episode-text-0')).toBeVisible();
  await page.route(`**${API}**`, route => route.fulfill({ status: 503, json: {} }));
  await page.reload();
  await expect(page.getByTestId('episode-text-0')).toContainText('Yesterday 5 cards were finished.');
  await expect(page.getByText('Could not refresh. State from 09:00.')).toBeVisible();
});

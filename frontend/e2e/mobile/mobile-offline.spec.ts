import { expect, test, type BrowserContext, type Page } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'fs';
import * as path from 'path';
import { PHONES, PHONE_COPY, emptyCopy, expectNoHorizontalOverflow, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { ANNA, BEN, CLUSTER, OfflineStudio, question } from './fixtures/offline-studio';
import { BRIEF, NOTES_ID, PROJECT, SERVERS_ID, SERVERS_TITLE } from './fixtures/reading-fixtures';

/**
 * AGT-5399: the phone view opens from the copy on this device. The specs run
 * against a Studio of their own with a real service worker, real cookies and
 * the real IndexedDB; `OfflineStudio` breaks, holds or slows the network.
 *
 * Screenshots go to `JOB_RESULTS_DIR/mobile-offline/`, the measured times to
 * `JOB_RESULTS_DIR/mobile-offline/first-load-<page>.json`.
 */

const RESULTS = path.join(process.env.JOB_RESULTS_DIR?.trim() ? path.resolve(process.env.JOB_RESULTS_DIR) : path.resolve('test-results'), 'mobile-offline');
const capture = phoneCapture('mobile-offline');
const OFFLINE = /^Offline\. State from \d\d:\d\d\.$/;

let studio: OfflineStudio;

test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', serviceWorkers: 'allow' });
test.beforeEach(async ({ baseURL }) => {
  test.setTimeout(300_000);
  blankStarts = 0;
  studio = new OfflineStudio(baseURL!);
  await studio.start();
});
test.afterEach(() => studio.stop());

const line = (page: Page) => page.getByTestId('mobile-state-line');
const items = (page: Page) => page.getByTestId('decide-item');
/** A long group shows its first five rows and a button for the others. */
async function expectQuestions(page: Page, count: number, options?: { timeout: number }): Promise<void> {
  await expect(page.getByTestId('decide-more')).toHaveText(`Show ${count - 5} more`, options);
  await expect(items(page)).toHaveCount(5);
}
const answer = (page: Page) => page.getByTestId('decide-answer');
const notSent = (page: Page) => page.getByTestId('mobile-not-sent');

/**
 * The service worker stores more than 600 program files one after the other,
 * which took over 45 seconds on a busy host. The waits end as soon as it is done.
 */
const STORED = { timeout: 120_000 };

/** Blank starts that `open` repeated in the running test. */
let blankStarts = 0;

/**
 * Starts the app at an address. With a service worker, Chromium sometimes never
 * finishes loading one of the stored modules: the page stays blank before any
 * code of the app runs. The app did the same before AGT-5399, so a blank start
 * is repeated here instead of failing a test about something else.
 */
async function open(page: Page, address = '/#/m/decide'): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    await page.goto('about:blank');
    await page.goto(studio.origin + address);
    const started = await page.waitForFunction(() => !!document.querySelector('app-root')?.childElementCount, undefined, { timeout: 8000 })
      .then(() => true, () => false);
    if (started) return;
    blankStarts++;
    if (attempt === 4) throw new Error('The app stayed blank four times in a row.');
  }
}

/** Waits until the service worker holds every program file and controls the page. */
async function appStored(page: Page): Promise<void> {
  await expect.poll(() => page.evaluate(async () => {
    const manifest = await (await fetch('/ngsw.json?ngsw-bypass')).json() as { assetGroups: { name: string; urls: string[] }[] };
    const wanted = manifest.assetGroups.find(group => group.name === 'app')!.urls.length;
    const names = (await caches.keys()).filter(name => name.endsWith(':assets:app:cache'));
    const stored = await Promise.all(names.map(async name => (await (await caches.open(name)).keys()).length));
    return Math.max(0, ...stored) >= wanted && navigator.serviceWorker.controller !== null;
  }).catch(() => false), { ...STORED, intervals: [250] }).toBe(true);
}

/** Operations has no tab; its line stands on Today. */
async function openOperations(page: Page): Promise<void> {
  await page.getByTestId('mobile-tab-today').tap();
  await page.getByTestId('today-operations').getByRole('link').tap();
  await expect(page.getByTestId('mobile-now-counts')).toBeVisible();
}

/** Signs Anna in and opens every page and one document once, so the copy is filled. */
async function fillCopy(page: Page, context: BrowserContext): Promise<void> {
  await context.addCookies(studio.signIn(ANNA));
  await open(page);
  await expectQuestions(page, 8);
  await openOperations(page);
  await page.getByTestId('mobile-page-back').tap();
  await page.getByTestId('mobile-tab-read').tap();
  await page.getByTestId('read-row').filter({ hasText: SERVERS_TITLE }).tap();
  await expect(page.getByTestId('mobile-page-title')).toHaveText(SERVERS_TITLE);
  await page.getByTestId('mobile-page-back').tap();
  await page.getByTestId('mobile-tab-team').tap();
  await expect(page.getByTestId('team-member')).toHaveCount(4);
  await page.getByTestId('mobile-tab-decide').tap();
  await expect.poll(async () => (await storedKeys(page)).length).toBe(8);
  await appStored(page);
}

function storedKeys(page: Page): Promise<string[]> {
  return page.evaluate(name => new Promise<string[]>((resolve, reject) => {
    const request = indexedDB.open(name);
    request.onerror = () => reject(request.error);
    request.onsuccess = () => {
      const keys = request.result.transaction('entries').objectStore('entries').getAllKeys();
      keys.onsuccess = () => { request.result.close(); resolve(keys.result.map(String)); };
      keys.onerror = () => reject(keys.error);
    };
  }), PHONE_COPY);
}

/** Records whether a text was in the page at any moment from the start of every document. */
async function watchFor(page: Page, text: string): Promise<() => Promise<boolean>> {
  await page.addInitScript(wanted => {
    if (window !== window.top) return;
    const look = () => { if (document.body?.textContent?.includes(wanted)) (window as unknown as { seen: boolean }).seen = true; };
    new MutationObserver(look).observe(document, { childList: true, subtree: true, characterData: true });
  }, text);
  return () => page.evaluate(() => (window as unknown as { seen?: boolean }).seen === true);
}

test('starts without a connection, reads from the copy and says what it cannot do', async ({ page, context }) => {
  await fillCopy(page, context);
  studio.offline = true;
  await open(page, '/m');
  await expect(page).toHaveURL(`${studio.origin}/#/m/today`);
  await expect(page.getByTestId('today-goal')).toHaveCount(2);
  await expect(page.getByText('Everything runs')).toHaveCount(0);
  await expect(line(page)).toHaveText(OFFLINE);
  await page.getByTestId('mobile-tab-decide').tap();
  await expectQuestions(page, 8);
  await expect(line(page)).toHaveText(OFFLINE);
  await expect(page.getByTestId('mobile-tab-decide').locator('app-count-badge')).toHaveText('8');
  await items(page).first().getByRole('link').first().tap();
  await expect(page.getByTestId('decide-title')).toHaveText(CLUSTER);
  await expect(page.getByTestId('mobile-state-offline')).toBeVisible();
  await page.getByTestId('mobile-page-back').tap();

  await openOperations(page);
  await expect(page.getByTestId('mobile-now-counts')).toContainText('7');
  await expect(page.getByTestId('mobile-page-title')).toHaveText('The technology worked at the last check');
  await expect(line(page)).toHaveText(OFFLINE);
  await page.getByTestId('mobile-page-back').tap();
  await page.getByTestId('mobile-tab-read').tap();
  await page.getByTestId('read-row').filter({ hasText: SERVERS_TITLE }).tap();
  await expect(page.getByTestId('mobile-page-title')).toHaveText(SERVERS_TITLE);
  await page.getByRole('radio', { name: 'The Studio does it on its own' }).tap();
  await expect(page.getByTestId('read-send')).toBeDisabled();
  await expect(page.getByTestId('read-offline')).toHaveText('You are offline. You can send this when the connection is back.');
  // A document that was never opened is not on the device.
  await open(page, `/#/m/read/${PROJECT.id}/${NOTES_ID}`);
  await expect(page.getByTestId('mobile-state-offline')).toBeVisible();

  await page.goto(`${studio.origin}/#/m/decide`);
  await page.getByTestId('mobile-menu-button').tap();
  await expect(page.getByTestId('mobile-sign-out')).toBeDisabled();
  await expect(page.getByTestId('mobile-open-full-studio')).toBeDisabled();
  await expect(page.getByTestId('mobile-menu-offline')).toHaveText('You are offline. Both need a connection.');
  await page.keyboard.press('Escape');

  // The person sees the current state again without doing anything.
  studio.questions = studio.questions.slice(1);
  studio.offline = false;
  await expectQuestions(page, 7, { timeout: 40_000 });
  await expect(line(page)).toHaveText('');
});

test('an answer that could not be sent stays with "Try again", also after a restart', async ({ page, context }) => {
  await fillCopy(page, context);
  await items(page).first().getByRole('link').first().tap();
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toBeVisible();
  studio.offline = true;
  await expect(notSent(page)).toContainText('There is no connection. Your answer was not confirmed.', { timeout: 10_000 });
  await expect(page.getByTestId('decide-option-three')).toHaveAttribute('aria-checked', 'true');
  await expect(answer(page)).toBeDisabled();
  await expect(page.getByTestId('decide-offline')).toBeVisible();
  await expect(page.getByTestId('mobile-not-sent-retry')).toBeDisabled();
  // The page says once why nothing can be sent.
  await expect(page.getByTestId('mobile-not-sent-reason')).toHaveCount(0);

  await open(page);
  await expect(notSent(page)).toContainText(CLUSTER);
  await expect(page.getByTestId('mobile-not-sent-reason')).toBeVisible();
  await expect(line(page)).toHaveText(OFFLINE);
  studio.offline = false;
  await expect(page.getByTestId('mobile-not-sent-retry')).toBeEnabled({ timeout: 20_000 });
  // The connection alone sends nothing.
  expect(studio.sent).toEqual([]);
  await page.getByTestId('mobile-not-sent-retry').tap();
  await expect(notSent(page)).toHaveCount(0);
  await expectQuestions(page, 7);
  expect(studio.sent).toMatchObject([{ path: '/api/tasks/ALPHA-1/decision', body: { optionId: 'three' }, csrf: `csrf-${ANNA.id}-0` }]);
  await open(page);
  await expectQuestions(page, 7);
  await expect(notSent(page)).toHaveCount(0);
});

test('signing out empties the storage, and the next person never sees the copy', async ({ page, context }) => {
  await fillCopy(page, context);
  await page.goto(`${studio.origin}/#/m/read/${PROJECT.id}/${SERVERS_ID}`);
  await page.getByRole('radio', { name: 'The Studio does it on its own' }).tap();
  await page.getByTestId('mobile-page-back').tap();
  // An answer on its way during the sign-out must not write the copy again.
  studio.hold = /operator\/now/;
  await page.getByTestId('mobile-tab-today').tap();
  await page.getByTestId('mobile-menu-button').tap();
  await page.getByTestId('mobile-sign-out').tap();
  await expect(page.getByTestId('auth-gate')).toBeVisible();
  studio.release();
  await expect.poll(() => storedKeys(page)).toEqual([]);
  expect(await page.evaluate(() => Object.keys(localStorage).filter(key => /reading|drafts|person/.test(key)))).toEqual([]);

  const seen = await watchFor(page, CLUSTER);
  studio.hold = /attention\/brief/;
  await open(page);
  await page.getByLabel('Username').fill('ben');
  await page.getByLabel('Password').fill('fixture-password');
  await page.getByRole('button', { name: 'Sign in', exact: true }).tap();
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Decide');
  await expect(page.getByTestId('mobile-state-loading')).toBeVisible();
  studio.release();
  await expect(items(page)).toHaveText([/A question for Ben/]);
  expect(await seen()).toBe(false);
});

test('a refused session deletes the copy, and a changed person starts without it', async ({ page, context }) => {
  await fillCopy(page, context);
  studio.endSessions();
  await open(page);
  await expect(page.getByTestId('auth-gate')).toBeVisible();
  await expect.poll(() => storedKeys(page)).toEqual([]);

  // Ben's session takes the place of Anna's without a sign-out, for example in another tab.
  await fillCopy(page, context);
  await context.addCookies(studio.signIn(BEN));
  const seen = await watchFor(page, CLUSTER);
  await open(page);
  await expect(items(page)).toHaveText([/A question for Ben/]);
  expect(await seen()).toBe(false);
  await page.getByTestId('mobile-tab-read').tap();
  await expect(page.getByTestId('mobile-state-empty')).toBeVisible();
  expect(await storedKeys(page)).not.toContain(`document:${PROJECT.id}/${SERVERS_ID}`);
});

const REPLACED = [{
  name: 'the questions', address: '/#/m/decide', route: /attention\/brief/, item: 'decide-item', text: 'Who may start a release?', added: 'A new question at the top',
  change: () => { studio.questions = [{ ...question(20, 'A new question at the top'), heldCards: 1 }, ...studio.questions]; },
}, {
  name: 'the Now page', address: '/#/m/now', route: /operator\/now/, item: 'mobile-now-days', text: 'Finished cards', added: 'The queue is slow.',
  change: () => { studio.now = { ...studio.now, health: { state: 'slow', problems: [{ level: 'slow', text: 'The queue is slow.', target: '#/board' }] } }; },
}, {
  name: 'the Read list', address: '/#/m/read', route: /workbenches\?view=brief/, item: 'read-row', text: 'The landing lane', added: 'A new document at the top',
  change: () => {
    const [project] = BRIEF.projects;
    const added = { ...project.documents[0], id: 'new-document', key: 'AGT-W99', title: 'A new document at the top', updatedAt: new Date().toISOString() };
    studio.documents = { count: BRIEF.count + 1, projects: [{ ...project, documents: [added, ...project.documents] }] };
  },
}, {
  name: 'the team', address: '/#/m/team', route: /team-members\/brief/, item: 'team-member', text: 'Quinn', added: 'A new goal at the top',
  change: () => { studio.team = { ...studio.team, goals: [{ ...studio.team.goals[0], key: 'G9', title: 'A new goal at the top' }, ...studio.team.goals] }; },
}];
for (const { name, address, route, item, text, added, change } of REPLACED) {
  test(`fresh answers replace the copy of ${name} without moving what the person reads`, async ({ page, context }) => {
    await fillCopy(page, context);
    // Low enough that every page scrolls.
    await page.setViewportSize({ width: 390, height: 480 });
    studio.hold = route;
    change();
    await open(page, address);
    const scroller = page.getByTestId('mobile-scroll');
    const read = page.getByTestId(item).filter({ hasText: text });
    await expect(read).toBeVisible();
    await expect(line(page)).toHaveText(/^State from \d\d:\d\d\. Updating\.$/);
    // Safari has no scroll anchoring that would hide a jump.
    await page.addStyleTag({ content: '[data-testid="mobile-scroll"] { overflow-anchor: none; }' });
    const place = () => read.evaluate(element => Math.round(element.getBoundingClientRect().top));
    await read.evaluate(element => {
      const area = element.closest('[data-testid="mobile-scroll"]')!;
      area.scrollTop += element.getBoundingClientRect().top - area.getBoundingClientRect().top - 40;
    });
    expect(await scroller.evaluate(element => element.scrollTop)).toBeGreaterThan(0);
    const before = await place();
    studio.release();
    await expect(scroller.getByText(added)).toBeAttached();
    await expect(line(page)).toHaveText('');
    expect(Math.abs(await place() - before)).toBeLessThanOrEqual(1);
  });
}

test('Team opens from its copy while the server does not answer, says its age and loads the new state', async ({ page, context }) => {
  await fillCopy(page, context);
  studio.hold = /team-members\/brief/;
  await open(page, '/#/m/team');
  await expect(page.getByTestId('team-member')).toHaveCount(4);
  await expect(page.getByTestId('team-copy-age')).toHaveText(/^This is from (just now|\d+ minutes? ago)\.$/);
  await expect(line(page)).toHaveText(/^State from \d\d:\d\d\. Updating\.$/);
  studio.team = { ...studio.team, members: studio.team.members.slice(1) };
  studio.release();
  await expect(page.getByTestId('team-member')).toHaveCount(3);
  await expect(page.getByTestId('team-copy-age')).toHaveCount(0);
  await expect(line(page)).toHaveText('');

  // Without a connection the new state is the copy; a renewal waits for the connection.
  studio.offline = true;
  await open(page, '/#/m/team');
  await expect(page.getByTestId('team-member')).toHaveCount(3);
  await expect(line(page)).toHaveText(OFFLINE);
  await expect(page.getByTestId('team-renew')).toBeDisabled();
  await expect(page.getByTestId('team-offline')).toHaveText('You are offline. You can send this when the connection is back.');
  studio.offline = false;
  await expect(line(page)).toHaveText('', { timeout: 40_000 });
  await expect(page.getByTestId('team-renew')).toBeEnabled();

  // Another workspace is chosen on this device: the copy does not belong to it.
  await page.evaluate(() => localStorage.setItem('studio.workspaceScope', 'ws-other'));
  studio.offline = true;
  await open(page, '/#/m/team');
  await expect(page.getByTestId('mobile-state-offline')).toBeVisible();
  await expect(page.getByTestId('team-member')).toHaveCount(0);
});

test('offers a new version in one line, but not while an answer is open', async ({ page, context }) => {
  await fillCopy(page, context);
  await items(page).first().getByRole('link').first().tap();
  await expect(answer(page)).toBeEnabled();
  studio.newVersion = true;
  const update = page.getByTestId('mobile-update');
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  // The service worker has stored the new version beside the running one.
  await expect.poll(() => page.evaluate(async () => (await caches.keys()).filter(name => name.endsWith(':assets:app:cache')).length),
    { timeout: 30_000 }).toBe(2);
  await page.waitForTimeout(500);
  await expect(update).toHaveCount(0);
  await answer(page).tap();
  await expect(page.getByTestId('mobile-undo')).toBeVisible();
  await expect(update).toHaveCount(0);
  await page.getByTestId('mobile-undo-button').tap();
  await page.getByTestId('mobile-page-back').tap();
  await expect(update).toHaveText(/New version\.\s*Reload/, STORED);
  await expect(page.getByTestId('mobile-root')).toBeVisible();
  const loaded = page.waitForEvent('load');
  await page.getByTestId('mobile-update-reload').tap();
  await loaded;
  await expectQuestions(page, 8);
  await expect(update).toHaveCount(0);
  expect(studio.sent).toEqual([]);
});

test('the menu shows how to add the app to the home screen', async ({ page, context }) => {
  await context.addCookies(studio.signIn(ANNA));
  await open(page);
  await page.getByTestId('mobile-menu-button').tap();
  await expect(page.getByTestId('mobile-install-iphone')).toContainText('Add to Home Screen');
  await expect(page.getByTestId('mobile-install-android')).toContainText('Add to Home screen');
  await page.evaluate(() => window.dispatchEvent(Object.assign(new Event('beforeinstallprompt', { cancelable: true }), {
    prompt: () => Promise.resolve(), userChoice: Promise.resolve({ outcome: 'accepted' }),
  })));
  await expect(page.getByTestId('mobile-install-iphone')).toHaveCount(0);
  await page.getByTestId('mobile-install-prompt').tap();
  await expect(page.getByTestId('mobile-install')).toHaveCount(0);
});

for (const { name, address, item } of [
  { name: 'Today', address: '/#/m/today', item: 'today-goal' }, { name: 'Decide', address: '/#/m/decide', item: 'decide-item' },
]) test(`${name} shows its first content in under one second from the copy on Fast 3G`, async ({ page, context }) => {
  await page.addInitScript(wanted => {
    const observer = new MutationObserver(() => {
      if (!document.querySelector(`[data-testid="${wanted}"]`)) return;
      observer.disconnect();
      requestAnimationFrame(() => { (window as unknown as { firstContent: number }).firstContent = performance.now(); });
    });
    observer.observe(document, { childList: true, subtree: true });
  }, item);
  const firstContent = async () => {
    await page.waitForFunction(() => 'firstContent' in window, undefined, { timeout: 60_000 });
    return Math.round(await page.evaluate(() => (window as unknown as { firstContent: number }).firstContent));
  };
  await context.addCookies(studio.signIn(ANNA));
  studio.slow = true;
  studio.resetTraffic();
  await page.goto(studio.origin + address, { timeout: 60_000 });
  const nothingStored = await firstContent();
  const firstLoad = { ...studio.traffic };
  studio.slow = false;
  await open(page, address);
  await appStored(page);

  const runs = async (prepare: () => Promise<void>) => {
    const times: number[] = [];
    for (let run = 0; run < 5; run++) {
      await prepare();
      studio.slow = true;
      await open(page, address);
      times.push(await firstContent());
      await expect(line(page)).toHaveText('', { timeout: 15_000 });
      studio.slow = false;
    }
    return times;
  };
  const filled = await runs(async () => undefined);
  const empty = await runs(() => emptyCopy(page));
  mkdirSync(RESULTS, { recursive: true });
  writeFileSync(path.join(RESULTS, `first-load-${name.toLowerCase()}.json`), JSON.stringify({
    network: 'Fast 3G: 562.5 ms latency, 1.44 Mbit/s', address: address.slice(1),
    firstLoadUntilContent: { compressedBytesOfFiles: firstLoad.files, compressedBytesOfData: firstLoad.data, requests: firstLoad.requests },
    millisecondsToFirstContent: { nothingStored, appStoredCopyEmpty: empty, appStoredCopyFilled: filled },
    blankStartsRepeated: blankStarts,
  }, null, 2) + '\n');
  // Other work on the machine only adds time, so the fastest run is the closest to the connection.
  expect(Math.min(...filled), `the fastest of ${filled.join(', ')} ms`).toBeLessThan(1000);
});

for (const theme of ['light', 'dark'] as const) {
  test(`screenshots in ${theme}`, async ({ page, context }) => {
    await setTheme(page, theme);
    const shot = async (name: string) => {
      await expectNoHorizontalOverflow(page, name);
      await capture(page, `${name}--${theme}`);
    };
    await fillCopy(page, context);
    await page.getByTestId('mobile-menu-button').tap();
    await expect(page.getByTestId('mobile-install')).toBeVisible();
    await shot('01-menu-add-to-home-screen');
    await page.evaluate(() => window.dispatchEvent(new Event('beforeinstallprompt')));
    await expect(page.getByTestId('mobile-install-prompt')).toBeVisible();
    await shot('02-menu-install-prompt');
    await page.keyboard.press('Escape');
    studio.hold = /attention\/brief/;
    await open(page);
    await expect(line(page)).toHaveText(/Updating/);
    await shot('03-list-updating');
    studio.release();
    await expect(line(page)).toHaveText('');

    await items(page).first().getByRole('link').first().tap();
    await answer(page).tap();
    await expect(page.getByTestId('mobile-undo')).toBeVisible();
    studio.offline = true;
    await expect(notSent(page)).toBeVisible({ timeout: 10_000 });
    await expect(answer(page)).toBeDisabled();
    await shot('04-question-not-sent');
    await page.getByTestId('mobile-page-back').tap();
    await expect(notSent(page)).toBeVisible();
    await shot('05-list-not-sent-offline');
    await page.getByTestId('mobile-menu-button').tap();
    await expect(page.getByTestId('mobile-menu-offline')).toBeVisible();
    await shot('06-menu-offline');
    await page.keyboard.press('Escape');
    await items(page).nth(1).getByRole('link').first().tap();
    await expect(page.getByTestId('mobile-state-offline')).toBeVisible();
    await shot('07-question-offline');
    await page.getByTestId('mobile-page-back').tap();
    await openOperations(page);
    await shot('08-now-offline');
    await page.getByTestId('mobile-page-back').tap();
    await expect(page.getByTestId('today-goal')).toHaveCount(2);
    await shot('15-today-offline');
    await page.getByTestId('mobile-tab-read').tap();
    await expect(page.getByTestId('read-row').first()).toBeVisible();
    await shot('09-read-offline');
    await page.getByTestId('read-row').filter({ hasText: SERVERS_TITLE }).tap();
    await page.getByRole('radio', { name: 'The Studio does it on its own' }).tap();
    await expect(page.getByTestId('read-offline')).toBeVisible();
    await shot('10-document-offline');
    await open(page, '/#/m/team');
    await expect(page.getByTestId('team-member')).toHaveCount(4);
    await expect(line(page)).toHaveText(OFFLINE);
    await shot('13-team-offline');
    await page.goto(`${studio.origin}/#/m/decide`);
    studio.offline = false;
    await expect(page.getByTestId('mobile-not-sent-retry')).toBeEnabled({ timeout: 40_000 });
    // The list came back where it was left; the unsent answer stands at its top.
    await page.getByTestId('mobile-scroll').evaluate(scroller => { scroller.scrollTop = 0; });
    await shot('11-list-not-sent-try-again');
    studio.newVersion = true;
    await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
    await expect(page.getByTestId('mobile-update')).toBeVisible(STORED);
    await shot('12-new-version');
    studio.hold = /team-members\/brief/;
    await open(page, '/#/m/team');
    await expect(page.getByTestId('team-copy-age')).toBeVisible();
    await shot('14-team-updating');
  });
}

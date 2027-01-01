/** Shared by the specs of the phone view `#/m/<page>`: a mocked backend, the phone sizes and the checks every page has to pass. */
import { expect, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'fs';
import * as path from 'path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { stubMockedStudioSession } from './mocked-shell';

export const PHONES = [
  { width: 390, height: 844 },
  { width: 360, height: 740 },
];
/** The board, the task list and the live board connection; the lanes of named cards and a result picture of one card are none of them. */
const BOARD_TRAFFIC = /\/api\/(?:v1\/)?tasks(?:\/(?!reference-status$|[^/?]+\/results\/)|\?|$)|\/api\/v1\/studio\/board|\/hubs\//;

export function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

interface Boot {
  requests: string[];
  errors: string[];
}

/** Load an address as a new document; `goto` to another hash of the same page only changes the hash. */
export async function load(page: Page, address: string): Promise<void> {
  await page.goto(address);
  await page.reload();
}

/** The database of the copy that the phone pages show first (AGT-5399). */
export const PHONE_COPY = 'atp.studio.mobile.copy';

/** Deletes the stored copy, so the next load shows what a person sees who opens the page for the first time. */
export async function emptyCopy(page: Page): Promise<void> {
  await page.evaluate(name => new Promise<void>((resolve, reject) => {
    const request = indexedDB.open(name);
    request.onerror = () => reject(request.error);
    request.onsuccess = () => {
      const transaction = request.result.transaction('entries', 'readwrite');
      transaction.objectStore('entries').clear();
      transaction.oncomplete = () => { request.result.close(); resolve(); };
      transaction.onabort = () => reject(transaction.error);
    };
  }), PHONE_COPY);
}

/** The choice "Open the full Studio" of one browser tab. */
export const FULL_STUDIO_KEY = 'atp.studio.mobile.full-studio';

/** For the desktop at phone size with touch: starts the tab as after "Open the full Studio". */
export async function chooseFullStudio(page: Page): Promise<void> {
  // The script also runs in sandboxed frames, which have no storage.
  await page.addInitScript(key => { if (window === window.top) sessionStorage.setItem(key, '1'); }, FULL_STUDIO_KEY);
}

/** Mock the backend as a signed-in local session and record every request. */
export async function mockBackend(page: Page, options: { networked?: boolean } = {}): Promise<Boot> {
  const boot: Boot = { requests: [], errors: [] };
  page.on('request', request => boot.requests.push(new URL(request.url()).pathname + new URL(request.url()).search));
  page.on('pageerror', error => boot.errors.push(error.stack ?? error.message));
  await page.route('**/hubs/**', route => route.abort());
  await page.route('**/update/status', route => json(route, { phase: 'idle', isRunning: false, behindBy: 0 }));
  await page.route('**/api/**', route => json(route, []));
  await page.route(/\/api\/workbenches\?view=brief$/, route => json(route, { count: 0, projects: [] }));
  await stubMockedStudioSession(page, { auth: !options.networked, workspaces: true });
  await page.route('**/api/workspaces/*/team-members/brief', route => json(route,
    { team: { state: 'standing-still', reason: 'no-members', canRenew: false, members: 0, workingMembers: 0 }, goals: [], members: [], activity: [] }));
  await page.route('**/api/operator/attention/brief', route => json(route, { counts: { questions: 0, accept: 0, stuck: 0 }, items: [], unread: 0 }));
  await page.route('**/api/operator/projects/brief', route => json(route,
    { measuredAt: null, workspaces: [], projects: [], totals: ['build', 'release', 'run', 'use', 'learn'].map(stage => ({ stage, value: null })) }));
  await page.route('**/api/operator/daily-update/episodes', route => json(route, { episodes: [], next: '2026-12-28T06:45:00.000Z' }));
  await page.route('**/api/workspace/speech', route => json(route, { keyStored: false, month: '2026-12', monthlyLimitUsd: 5, usedUsd: 0, calculated: true }));
  await page.route('**/api/operator/servers/brief', route => json(route, { at: '2026-12-27T09:00:00.000Z', servers: [] }));
  await page.route('**/api/crash-recovery/pending', route => json(route, { pending: [] }));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  // The desktop reads these as objects when "Open the full Studio" or "/" starts it.
  await page.route(/\/api\/projects\/[^/]+\/milestones(\?|$)/, route => json(route, fixtureMilestoneList([])));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route('**/api/runner/orchestrator-feed**', route => json(route, { entries: [], generatedAtUtc: '2026-12-27T09:00:00.000Z' }));
  await page.route('**/api/cli/quota**', route => json(route, { at: '2026-12-27T09:00:00.000Z', ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/usage/cockpit**', route => json(route, { workspaceId: 'ws-default', clis: [], cost: null }));
  await page.route('**/api/operator/now', route => json(route, {
    at: '2026-12-27T09:00:00.000Z', timeZone: 'UTC', health: { state: 'good', problems: [] },
    counts: { running: 0, waiting: 0, inReview: 0, finishedToday: 0 }, days: [], running: [],
    version: null, subscriptions: [], unavailable: [],
  }));
  return boot;
}

export function boardTraffic(boot: Boot): string[] {
  return boot.requests.filter(url => BOARD_TRAFFIC.test(url));
}

export async function setTheme(page: Page, theme: 'light' | 'dark'): Promise<void> {
  // The script also runs in sandboxed frames, which have no storage.
  await page.addInitScript(value => { if (window === window.top) localStorage.setItem('atp.studio.theme', value); }, theme);
}

/** `scrolls` selects an area that may scroll inside itself, such as a wide table. */
export async function expectNoHorizontalOverflow(page: Page, label: string, scrolls = ':not(*)'): Promise<void> {
  const overflow = await page.evaluate(inside => {
    const width = window.innerWidth;
    const wide = [...document.querySelectorAll<HTMLElement>('body *')]
      .filter(element => {
        const rect = element.getBoundingClientRect();
        return rect.width > 0 && rect.height > 0 && (rect.right > width + 0.5 || rect.left < -0.5)
          && getComputedStyle(element).position !== 'fixed' && !element.closest('[aria-hidden="true"]')
          && !element.parentElement?.closest(inside);
      })
      .slice(0, 5)
      .map(element => `${element.tagName.toLowerCase()}.${element.className}`);
    return { scroll: document.documentElement.scrollWidth - width, wide };
  }, scrolls);
  expect(overflow.scroll, `${label}: the document is not wider than the screen`).toBeLessThanOrEqual(0);
  expect(overflow.wide, `${label}: no element reaches past the screen`).toEqual([]);
}

export const LONG_WORD = 'W'.repeat(120);

/** Use the rendered heading for titles that the page generates from fixed copy. */
export async function expectFixedHeadingFits(heading: Locator): Promise<void> {
  await expect(heading).toBeVisible();
  await heading.evaluate((el, word) => { el.textContent = word; }, LONG_WORD);
  await expectLongWordFits(heading);
}

export async function expectLongWordFits(heading: Locator): Promise<void> {
  const page = heading.page();
  await expect(heading).toBeVisible();
  await page.evaluate(() => document.fonts.ready);
  for (const viewport of PHONES) {
    await page.setViewportSize(viewport);
    await expect(heading).toHaveText(LONG_WORD);
    const overflow = await heading.evaluate(el => el.scrollWidth - el.clientWidth);
    expect(overflow, `heading at ${viewport.width} px`).toBeLessThanOrEqual(1);
    await expectNoHorizontalOverflow(page, `long heading at ${viewport.width} px`);
  }
}

/** Screenshots go to `JOB_RESULTS_DIR/<folder>/`. */
export function phoneCapture(folder: string): (page: Page, name: string, part?: Locator) => Promise<void> {
  const root = process.env.JOB_RESULTS_DIR?.trim() ? path.resolve(process.env.JOB_RESULTS_DIR) : path.resolve('test-results');
  return async (page, name, part) => {
    mkdirSync(path.join(root, folder), { recursive: true });
    // The sheet rises for 0.22 s; capture its resting place.
    await page.evaluate(() => Promise.all(document.getAnimations()
      .filter(animation => animation.effect?.getComputedTiming().iterations !== Infinity)
      // An animation that is replaced meanwhile has nothing left to wait for.
      .map(animation => animation.finished.catch(() => undefined))));
    await (part ?? page).screenshot({ path: path.join(root, folder, `${name}.png`) });
  };
}

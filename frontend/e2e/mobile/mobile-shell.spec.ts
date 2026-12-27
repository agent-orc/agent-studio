import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'fs';
import * as path from 'path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * AGT-5394: the phone view `#/m/<page>`. Four pages behind a navigation bar at
 * the bottom, a menu, and the entry rule that sends a touch phone to Decide.
 * The phone view must not load the board: no `/api/tasks`, no board read and
 * no live board connection. The backend is fully mocked; requests are recorded.
 *
 * Screenshots of every state at 390x844 in light and dark go to
 * `JOB_RESULTS_DIR/mobile-shell/`.
 */

const PHONES = [
  { width: 390, height: 844 },
  { width: 360, height: 740 },
];
const DESKTOP = { width: 1440, height: 900 };
const PAGES = [
  { id: 'decide', title: 'Decide' },
  { id: 'read', title: 'Read' },
  { id: 'team', title: 'Team' },
  { id: 'now', title: 'Now' },
] as const;
const RESULTS_DIR = path.join(process.env.JOB_RESULTS_DIR?.trim()
  ? path.resolve(process.env.JOB_RESULTS_DIR)
  : path.resolve('test-results'), 'mobile-shell');
const FULL_STUDIO_KEY = 'atp.studio.mobile.full-studio';
/** The board, the task list and the live board connection. */
const BOARD_TRAFFIC = /\/api\/(?:v1\/)?tasks(?:[/?]|$)|\/api\/v1\/studio\/board|\/hubs\//;

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

interface Boot {
  requests: string[];
  errors: string[];
}

/** Load an address as a new document; `goto` to another hash of the same page only changes the hash. */
async function load(page: Page, address: string): Promise<void> {
  await page.goto(address);
  await page.reload();
}

/** Mock the backend as a signed-in local session and record every request. */
async function mockBackend(page: Page, options: { networked?: boolean } = {}): Promise<Boot> {
  const boot: Boot = { requests: [], errors: [] };
  page.on('request', request => boot.requests.push(new URL(request.url()).pathname + new URL(request.url()).search));
  page.on('pageerror', error => boot.errors.push(error.stack ?? error.message));
  await page.route('**/hubs/**', route => route.abort());
  await page.route('**/update/status', route => json(route, { phase: 'idle', isRunning: false, behindBy: 0 }));
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { auth: !options.networked });
  await page.route('**/api/operator/attention/brief', route => json(route, { counts: { questions: 0, accept: 0, stuck: 0 }, items: [], unread: 0 }));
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

function boardTraffic(boot: Boot): string[] {
  return boot.requests.filter(url => BOARD_TRAFFIC.test(url));
}

async function setTheme(page: Page, theme: 'light' | 'dark'): Promise<void> {
  await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
}

async function expectNoHorizontalOverflow(page: Page, label: string): Promise<void> {
  const overflow = await page.evaluate(() => {
    const width = window.innerWidth;
    const wide = [...document.querySelectorAll<HTMLElement>('body *')]
      .filter(element => {
        const rect = element.getBoundingClientRect();
        return rect.width > 0 && rect.height > 0 && (rect.right > width + 0.5 || rect.left < -0.5)
          && getComputedStyle(element).position !== 'fixed' && !element.closest('[aria-hidden="true"]');
      })
      .slice(0, 5)
      .map(element => `${element.tagName.toLowerCase()}.${element.className}`);
    return { scroll: document.documentElement.scrollWidth - width, wide };
  });
  expect(overflow.scroll, `${label}: the document is not wider than the screen`).toBeLessThanOrEqual(0);
  expect(overflow.wide, `${label}: no element reaches past the screen`).toEqual([]);
}

async function expectPage(page: Page, title: string): Promise<void> {
  await expect(page.getByTestId('mobile-page-title')).toHaveText(title);
}

async function capture(page: Page, name: string): Promise<void> {
  mkdirSync(RESULTS_DIR, { recursive: true });
  // The sheet rises for 0.22 s; capture its resting place.
  await page.evaluate(() => Promise.all(document.getAnimations()
    .filter(animation => animation.effect?.getComputedTiming().iterations !== Infinity)
    .map(animation => animation.finished)));
  await page.screenshot({ path: path.join(RESULTS_DIR, `${name}.png`) });
}

for (const phone of PHONES) {
  test.describe(`phone view at ${phone.width}x${phone.height}`, () => {
    test.use({ viewport: phone, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

    test('opens each page by address without loading the board', async ({ page }) => {
      const boot = await mockBackend(page);
      for (const { id, title } of PAGES) {
        await load(page, `/#/m/${id}`);
        await expectPage(page, title);
        // The Now page is built (AGT-5398); mobile-now.spec.ts covers its content.
        if (id !== 'now') {
          await expect(page.getByText(id === 'decide' ? 'No question waits for you.' : 'This page is being built.')).toBeVisible();
        }
        await expect(page.getByTestId(`mobile-tab-${id}`)).toHaveAttribute('aria-current', 'page');
        await expect(page.getByTestId('app-shell')).toHaveCount(0);
        await expectNoHorizontalOverflow(page, `#/m/${id}`);
      }
      // A sub-path shows its page without the navigation bar.
      await load(page, '/#/m/read/agent-studio/two-servers');
      await expectPage(page, 'Read');
      await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
      await expectNoHorizontalOverflow(page, '#/m/read/<project>/<document>');
      // Its back button leads up the path and brings the navigation bar back.
      await page.getByTestId('mobile-page-back').tap();
      await expect(page).toHaveURL(/#\/m\/read\/agent-studio$/);
      await page.getByTestId('mobile-page-back').tap();
      await expect(page).toHaveURL(/#\/m\/read$/);
      await expect(page.getByTestId('mobile-tabs')).toBeVisible();
      await page.waitForTimeout(1000);
      expect(boardTraffic(boot), 'board, task list or live board connection').toEqual([]);
      expect(boot.errors).toEqual([]);
    });

    test('switches pages by tap and goes back through history', async ({ page }) => {
      const boot = await mockBackend(page);
      await page.goto('/#/m');
      await expectPage(page, 'Decide');
      await expect(page).toHaveURL(/#\/m\/decide$/);
      for (const { id, title } of PAGES.slice(1)) {
        await page.getByTestId(`mobile-tab-${id}`).tap();
        await expectPage(page, title);
        await expect(page).toHaveURL(new RegExp(`#/m/${id}$`));
      }
      const tab = await page.getByTestId('mobile-tab-now').boundingBox();
      expect(tab!.height, 'the tab is a 48 px touch target').toBeGreaterThanOrEqual(48);
      await page.goBack();
      await expectPage(page, 'Team');
      await page.goBack();
      await expectPage(page, 'Read');
      await page.goForward();
      await expectPage(page, 'Team');
      expect(boardTraffic(boot)).toEqual([]);
      expect(boot.errors).toEqual([]);
    });

    test('offers the menu with theme, and it closes by tap outside and by back', async ({ page }) => {
      const boot = await mockBackend(page);
      await page.goto('/#/m/read');
      await expectPage(page, 'Read');
      await page.getByTestId('mobile-menu-button').tap();
      const menu = page.getByTestId('mobile-menu');
      await expect(menu).toBeVisible();
      await expect(page.getByTestId('mobile-open-full-studio')).toBeVisible();
      await page.getByTestId('mobile-theme-dark').tap();
      await expect(page.locator('html')).toHaveAttribute('data-studio-theme', 'dark');
      await page.getByTestId('mobile-theme-light').tap();
      await expect(page.locator('html')).toHaveAttribute('data-studio-theme', 'light');

      await page.mouse.click(phone.width / 2, 40);
      await expect(menu).toHaveCount(0);
      await expect(page).toHaveURL(/#\/m\/read$/);

      await page.getByTestId('mobile-menu-button').tap();
      await expect(menu).toBeVisible();
      await page.goBack();
      await expect(menu).toHaveCount(0);
      await expectPage(page, 'Read');
      await expect(page).toHaveURL(/#\/m\/read$/);

      await page.getByTestId('mobile-menu-button').tap();
      await expect(menu).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(menu).toHaveCount(0);
      await expect(page).toHaveURL(/#\/m\/read$/);
      expect(boardTraffic(boot)).toEqual([]);
      expect(boot.errors).toEqual([]);
    });

    test('"Open the full Studio" starts the desktop and is remembered on this device', async ({ page }) => {
      const boot = await mockBackend(page);
      await page.goto('/#/m/decide');
      await expectPage(page, 'Decide');
      await page.getByTestId('mobile-menu-button').tap();
      await page.getByTestId('mobile-open-full-studio').tap();
      await expect(page.getByTestId('app-shell')).toBeVisible();
      await expect(page.getByTestId('mobile-root')).toHaveCount(0);
      await expect(page).not.toHaveURL(/#\/m\//);
      await expect.poll(() => boardTraffic(boot).length, { message: 'the desktop loads the board' }).toBeGreaterThan(0);
      expect(await page.evaluate(key => localStorage.getItem(key), FULL_STUDIO_KEY)).toBe('1');
      expect(boot.errors).toEqual([]);

      // The entry rule now keeps the desktop on this device.
      await page.goto('/');
      await expect(page.getByTestId('app-shell')).toBeVisible();
      await expect(page.getByTestId('mobile-root')).toHaveCount(0);
    });

    test('entry rule: a touch phone without a hash route opens Decide', async ({ page }) => {
      const boot = await mockBackend(page);
      await page.goto('/');
      await expectPage(page, 'Decide');
      await expect(page).toHaveURL(/#\/m\/decide$/);
      await expect(page.getByTestId('app-shell')).toHaveCount(0);
      // A desktop address keeps the desktop.
      await page.goto('/#/board');
      await expect(page.getByTestId('app-shell')).toBeVisible();
      expect(boot.errors).toEqual([]);
    });
  });
}

test.describe('notices in the phone view', () => {
  test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true });

  test('the public demo banner stays above the page', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {}, publicDemo: { active: true } }));
    await load(page, '/#/m/decide');
    await expectPage(page, 'Decide');
    const banner = await page.getByTestId('public-demo-banner').boundingBox();
    const title = await page.getByTestId('mobile-page-title').boundingBox();
    expect(banner, 'the banner is visible').not.toBeNull();
    expect(banner!.y + banner!.height).toBeLessThanOrEqual(title!.y);
    await expect(page.getByTestId('mobile-tab-now')).toBeInViewport();
    await expectNoHorizontalOverflow(page, 'demo banner');
    expect(boot.errors).toEqual([]);
  });
});

test.describe('phone width without touch', () => {
  test.use({ viewport: PHONES[0], hasTouch: false, reducedMotion: 'reduce' });

  test('keeps the desktop and offers "Phone view" in the More menu', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/');
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await expect(page.getByTestId('mobile-root')).toHaveCount(0);
    await page.getByTestId('studio-topbar-more').click();
    await expect(page.getByTestId('studio-phone-view')).toBeVisible();
    await capture(page, 'desktop-more-phone-view--light');
    await page.getByTestId('studio-phone-view').click();
    await expectPage(page, 'Decide');
    await expect(page).toHaveURL(/#\/m\/decide$/);
    await expect(page.getByTestId('app-shell')).toHaveCount(0);
    await page.goBack();
    await expect(page.getByTestId('app-shell')).toBeVisible();
    expect(boot.errors).toEqual([]);
  });
});

test.describe('desktop', () => {
  test.use({ viewport: DESKTOP });

  test('/ still opens the desktop', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/');
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await expect(page.getByTestId('studio-shell-root')).toBeVisible();
    await expect(page.getByTestId('mobile-root')).toHaveCount(0);
    await expect(page.getByTestId('studio-phone-view')).toHaveCount(0);
    expect(boot.errors).toEqual([]);
  });
});

test.describe('sign-in at 390 px', () => {
  test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

  test('signs in and returns to the phone route', async ({ page }) => {
    const boot = await mockBackend(page, { networked: true });
    const signedOut = { profile: 'networked', bootstrapRequired: false, authenticated: false, user: null };
    const user = {
      id: 'u-owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [],
      disabled: false, mustChangePassword: false, hasFactor: true,
    };
    await page.route('**/api/auth/status', route => json(route, signedOut));
    await page.route('**/api/auth/login', route => json(route, { ...signedOut, authenticated: true, user }));
    await page.goto('/#/m/read');
    await expect(page.getByTestId('auth-gate')).toBeVisible();
    await expectNoHorizontalOverflow(page, 'sign-in');
    await capture(page, 'sign-in--light');
    await page.getByLabel('Username').fill('owner');
    await page.getByLabel('Password').fill('fixture-password');
    await page.getByRole('button', { name: 'Sign in', exact: true }).tap();
    await expectPage(page, 'Read');
    await expect(page).toHaveURL(/#\/m\/read$/);
    await page.getByTestId('mobile-menu-button').tap();
    await expect(page.getByTestId('mobile-sign-out')).toBeVisible();
    expect(boardTraffic(boot)).toEqual([]);
    expect(boot.errors).toEqual([]);
  });
});

test.describe('screenshots at 390x844', () => {
  test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

  for (const theme of ['light', 'dark'] as const) {
    test(`every state in ${theme}`, async ({ page }) => {
      const boot = await mockBackend(page);
      await setTheme(page, theme);
      for (const { id, title } of PAGES) {
        await page.goto(`/#/m/${id}`);
        await expectPage(page, title);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await capture(page, `page-${id}--${theme}`);
      }
      await page.goto('/#/m/read/agent-studio/two-servers');
      await expectPage(page, 'Read');
      await capture(page, `sub-page--${theme}`);

      await load(page, '/#/m/decide');
      await expectPage(page, 'Decide');
      await page.getByTestId('mobile-menu-button').tap();
      await expect(page.getByTestId('mobile-menu')).toBeVisible();
      await capture(page, `menu--${theme}`);
      await page.keyboard.press('Escape');
      await expect(page.getByTestId('mobile-menu')).toHaveCount(0);

      // A page whose code is still loading shows the skeleton; one that fails offers "Try again".
      let release: () => void = () => undefined;
      const held = new Promise<void>(resolve => { release = resolve; });
      await page.route('**/*.js', async route => {
        await held;
        await route.abort();
      });
      await page.getByTestId('mobile-tab-team').tap();
      await expect(page.getByTestId('mobile-state-loading')).toBeVisible();
      await capture(page, `loading--${theme}`);
      release();
      await expect(page.getByTestId('mobile-state-error')).toBeVisible();
      await expect(page.getByTestId('mobile-state-retry')).toBeVisible();
      await capture(page, `error--${theme}`);
      expect(boardTraffic(boot)).toEqual([]);
    });
  }
});

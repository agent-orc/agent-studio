import { expect, test, type Page } from '@playwright/test';
import { PHONES, boardTraffic, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5394: the phone view `#/m/<page>`. Four pages behind a navigation bar at
 * the bottom, a menu, and the entry rule that sends a touch phone to Decide.
 * The phone view must not load the board: no `/api/tasks`, no board read and
 * no live board connection. The backend is fully mocked; requests are recorded.
 *
 * Screenshots of every state at 390x844 in light and dark go to
 * `JOB_RESULTS_DIR/mobile-shell/`.
 */

const DESKTOP = { width: 1440, height: 900 };
const PAGES = [
  { id: 'decide', title: 'Decide' },
  { id: 'read', title: 'Read' },
  { id: 'team', title: 'Team' },
  { id: 'now', title: 'Now' },
] as const;
const FULL_STUDIO_KEY = 'atp.studio.mobile.full-studio';
const capture = phoneCapture('mobile-shell');

async function expectPage(page: Page, title: string): Promise<void> {
  await expect(page.getByTestId('mobile-page-title')).toHaveText(title);
}

for (const phone of PHONES) {
  test.describe(`phone view at ${phone.width}x${phone.height}`, () => {
    test.use({ viewport: phone, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

    test('opens each page by address without loading the board', async ({ page }) => {
      const boot = await mockBackend(page);
      for (const { id, title } of PAGES) {
        await load(page, `/#/m/${id}`);
        await expectPage(page, title);
        // Read (AGT-5396) and Now (AGT-5398) are built; mobile-read.spec.ts and mobile-now.spec.ts cover their content.
        if (id !== 'read' && id !== 'now') {
          await expect(page.getByText(id === 'decide' ? 'No question waits for you.' : 'This page is being built.')).toBeVisible();
        }
        await expect(page.getByTestId(`mobile-tab-${id}`)).toHaveAttribute('aria-current', 'page');
        await expect(page.getByTestId('app-shell')).toHaveCount(0);
        await expectNoHorizontalOverflow(page, `#/m/${id}`);
      }
      // A sub-path shows its page without the navigation bar.
      await load(page, '/#/m/team/agent-studio/quinn');
      await expectPage(page, 'Team');
      await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
      await expectNoHorizontalOverflow(page, '#/m/team/<project>/<member>');
      // Its back button leads up the path and brings the navigation bar back.
      await page.getByTestId('mobile-page-back').tap();
      await expect(page).toHaveURL(/#\/m\/team\/agent-studio$/);
      await page.getByTestId('mobile-page-back').tap();
      await expect(page).toHaveURL(/#\/m\/team$/);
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
      await page.goto('/#/m/team/agent-studio/quinn');
      await expectPage(page, 'Team');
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

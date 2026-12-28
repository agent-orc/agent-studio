import { expect, test, type Page } from '@playwright/test';
import { PHONES, boardTraffic, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5495: a sub-app (`#/apps/<id>`) replaces the Studio shell, "Studio" leads
 * back, and "Open at start on this device" opens it for a visit without an
 * address. The backend is mocked. Screenshots at 1440 and 390 px in light and
 * dark go to `JOB_RESULTS_DIR/sub-apps/`.
 */

const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const START_KEY = 'atp.studio.sub-app.start';
const APP_URL = /#\/apps\/morning-round\/fixture-project\/all$/;
const capture = phoneCapture('sub-apps');

async function expectMorningRound(page: Page): Promise<void> {
  await expect(page.getByTestId('sub-app-name')).toHaveText('Morning round');
  await expect(page.getByTestId('morning-round')).toBeVisible();
  await expect(page).toHaveURL(APP_URL);
  await expect(page.getByTestId('app-shell')).toHaveCount(0);
  await expect(page.getByTestId('mobile-root')).toHaveCount(0);
}

async function toggleStart(page: Page): Promise<void> {
  await page.getByTestId('sub-app-studio-options').click();
  await page.getByTestId('sub-app-studio-menu-item-open-at-start').click();
}

const startChoice = (page: Page) => page.evaluate(key => localStorage.getItem(key), START_KEY);

test.describe('desktop at 1440 px', () => {
  test.use({ ...DESKTOP, reducedMotion: 'reduce' });

  for (const address of ['/board', '/workspace/settings/overview']) {
    test(`opens from the account menu and returns to ${address}`, async ({ page }) => {
      const boot = await mockBackend(page);
      await page.goto(`/#${address}`);
      await expect(page.getByTestId('app-shell')).toBeVisible();
      const title = await page.getByTestId('studio-view-title').textContent();
      const before = page.url();
      await page.getByTestId('studio-titlebar-account').click();
      const row = page.getByTestId('studio-account-menu-item-sub-app-morning-round');
      await expect(row).toContainText('Experiment');
      await row.click();
      await expectMorningRound(page);

      await page.getByTestId('sub-app-studio').click();
      await expect(page.getByTestId('app-shell')).toBeVisible();
      await expect(page.getByTestId('studio-view-title')).toHaveText(title!);
      await expect(page).toHaveURL(before);
      await page.goBack();
      await expectMorningRound(page);
      await page.goBack();
      await expect(page.getByTestId('app-shell')).toBeVisible();
      await expect(page).toHaveURL(before);
      expect(boot.errors).toEqual([]);
    });
  }

  test('opens by address without starting the desktop', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/#/apps/morning-round');
    await expectMorningRound(page);
    await page.waitForTimeout(1000);
    expect(boardTraffic(boot), 'board, task list or live board connection').toEqual([]);
    await page.getByTestId('sub-app-studio').click();
    await expect(page.getByTestId('app-shell')).toBeVisible();
    expect(boot.errors).toEqual([]);
  });

  test('"Open at start on this device" opens it for a visit without an address only', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/#/apps/morning-round');
    await expectMorningRound(page);
    await toggleStart(page);
    expect(await startChoice(page)).toBe('morning-round');

    await page.goto('/');
    await expectMorningRound(page);
    await load(page, '/#/board');
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await expect(page).toHaveURL(/#\/board$/);
    await expect(page.getByTestId('sub-app-root')).toHaveCount(0);
    await load(page, '/#/m/read');
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Read');

    // "Studio" keeps the choice; the same menu clears it.
    await page.goto('/');
    await expectMorningRound(page);
    await page.getByTestId('sub-app-studio').click();
    await expect(page.getByTestId('app-shell')).toBeVisible();
    expect(await startChoice(page)).toBe('morning-round');
    await page.goto('/');
    await expectMorningRound(page);
    await toggleStart(page);
    expect(await startChoice(page)).toBeNull();
    await page.goto('/');
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await expect(page.getByTestId('sub-app-root')).toHaveCount(0);
    expect(boot.errors).toEqual([]);
  });

  test('an unknown id opens the normal Studio', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/#/apps/nope');
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await expect(page).not.toHaveURL(/apps/);
    expect(boot.errors).toEqual([]);
  });
});

test.describe('phone at 390 px', () => {
  test.use({ ...PHONE, reducedMotion: 'reduce' });

  test('opens from the phone menu and returns to the page before it', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/#/m/team');
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Team');
    await page.getByTestId('mobile-menu-button').tap();
    await page.getByTestId('mobile-sub-app-morning-round').tap();
    await expectMorningRound(page);
    for (const id of ['sub-app-studio', 'sub-app-studio-options']) {
      const box = await page.getByTestId(id).boundingBox();
      expect(Math.min(box!.width, box!.height), `${id} is a 44 px touch target`).toBeGreaterThanOrEqual(44);
    }
    await page.getByTestId('sub-app-studio').tap();
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Team');
    await expect(page).toHaveURL(/#\/m\/team$/);
    await page.goBack();
    await expectMorningRound(page);
    await page.goBack();
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Team');
    await expect(page.getByTestId('mobile-menu')).toHaveCount(0);
    expect(boardTraffic(boot)).toEqual([]);
    expect(boot.errors).toEqual([]);
  });

  test('the start choice comes before the phone rule, an address before both', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/#/apps/morning-round');
    await expectMorningRound(page);
    await toggleStart(page);
    await page.goto('/');
    await expectMorningRound(page);
    await page.getByTestId('sub-app-studio').tap();
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Nothing needs you today');
    await load(page, '/#/m/now');
    await expect(page.getByTestId('mobile-page-title')).toHaveText('The technology works');
    await load(page, '/#/apps/nope');
    await expect(page.getByTestId('mobile-page-title')).toHaveText('Nothing needs you today');
    expect(boot.errors).toEqual([]);
  });

  test('the public demo banner stays above the frame', async ({ page }) => {
    await mockBackend(page);
    await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {}, publicDemo: { active: true } }));
    await load(page, '/#/apps/morning-round');
    await expectMorningRound(page);
    const banner = await page.getByTestId('public-demo-banner').boundingBox();
    const name = await page.getByTestId('sub-app-name').boundingBox();
    expect(banner!.y + banner!.height).toBeLessThanOrEqual(name!.y);
    await expectNoHorizontalOverflow(page, 'demo banner');
  });
});

test.describe('phone width without touch', () => {
  test.use({ viewport: PHONES[0], hasTouch: false, reducedMotion: 'reduce' });

  test('the More menu lists it next to the phone view', async ({ page }) => {
    const boot = await mockBackend(page);
    await page.goto('/');
    await page.getByTestId('studio-topbar-more').click();
    await expect(page.getByTestId('studio-phone-view')).toBeVisible();
    await capture(page, 'more-menu-390--light');
    await page.getByTestId('studio-sub-app-morning-round').click();
    await expectMorningRound(page);
    expect(boot.errors).toEqual([]);
  });
});

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`screenshots at ${width} px`, () => {
    test.use({ ...options, reducedMotion: 'reduce' });

    for (const theme of ['light', 'dark'] as const) {
      test(`page and menus in ${theme}`, async ({ page }) => {
        const boot = await mockBackend(page);
        await setTheme(page, theme);
        await page.goto('/#/apps/morning-round');
        await expectMorningRound(page);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await expectNoHorizontalOverflow(page, `${width} px`);
        const cut = await page.getByTestId('sub-app-name').evaluate(name => name.scrollWidth > name.clientWidth);
        expect(cut, 'the name is not cut').toBe(false);
        await capture(page, `morning-round-${width}--${theme}`);
        await toggleStart(page);
        await page.getByTestId('sub-app-studio-options').click();
        await expect(page.getByTestId('sub-app-studio-menu-item-open-at-start')).toContainText('On.');
        await capture(page, `start-choice-${width}--${theme}`);
        await load(page, width === 390 ? '/#/m/decide' : '/#/board');
        await page.getByTestId(width === 390 ? 'mobile-menu-button' : 'studio-titlebar-account').click();
        await expect(page.getByTestId(width === 390 ? 'mobile-sub-app-morning-round' : 'studio-account-menu-item-sub-app-morning-round')).toBeVisible();
        await capture(page, `entry-${width}--${theme}`);
        expect(boot.errors).toEqual([]);
      });
    }
  });
}

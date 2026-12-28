import { expect, test, type Page } from '@playwright/test';
import { FULL_STUDIO_KEY, PHONES, boardTraffic, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5394: the phone view `#/m/<page>`. The pages behind a navigation bar at the
 * bottom, Operations below Today (AGT-5588), a menu, and the rule what a phone opens for an address (AGT-5586).
 * The phone view must not load the board: no `/api/tasks`, no board read and
 * no live board connection. The backend is fully mocked; requests are recorded.
 *
 * Screenshots of every state at 390x844 in light and dark go to
 * `JOB_RESULTS_DIR/mobile-shell/`.
 */

const DESKTOP = { width: 1280, height: 800 };
const TURNED = { width: 844, height: 390 };
const PAGES = [
  { id: 'today', title: 'Nothing needs you today' },
  { id: 'decide', title: 'Decide' },
  { id: 'projects', title: 'Projects' },
  { id: 'read', title: 'Read' },
  { id: 'team', title: 'Team' },
] as const;
/** The title of the start page while nothing waits. */
const TODAY = PAGES[0].title;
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
        if (id === 'team') {
          await expect(page.getByText('There is no open goal. The owner creates goals on the desktop.')).toBeVisible();
        } else if (id === 'decide') {
          await expect(page.getByText('You are done. New questions appear here.')).toBeVisible();
        }
        await expect(page.getByTestId(`mobile-tab-${id}`)).toHaveAttribute('aria-current', 'page');
        await expect(page.getByTestId('app-shell')).toHaveCount(0);
        await expectNoHorizontalOverflow(page, `#/m/${id}`);
      }
      // Operations stands below Today and has no tab.
      await load(page, '/#/m/now');
      await expectPage(page, 'The technology works');
      await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
      await expectNoHorizontalOverflow(page, '#/m/now');
      await page.getByTestId('mobile-page-back').tap();
      await expect(page).toHaveURL(/#\/m\/today$/);
      await expect(page.getByTestId('mobile-tabs')).toBeVisible();
      // A sub-path shows its page without the navigation bar.
      await load(page, '/#/m/team/member/prs_quinn');
      await expect(page.getByTestId('mobile-page-team-member')).toBeVisible();
      await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
      await expectNoHorizontalOverflow(page, '#/m/team/member/<instance>');
      // Its back button leads up the path and brings the navigation bar back.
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
      await expectPage(page, TODAY);
      await expect(page).toHaveURL(/#\/m\/today$/);
      await expect(page.getByTestId('mobile-tabs').locator('.m-tab')).toHaveText(['Today', 'Decide', 'Projects', 'Read', 'Team']);
      for (const { id, title } of PAGES.slice(1)) {
        await page.getByTestId(`mobile-tab-${id}`).tap();
        await expectPage(page, title);
        await expect(page).toHaveURL(new RegExp(`#/m/${id}$`));
      }
      const tab = await page.getByTestId('mobile-tab-team').boundingBox();
      expect(tab!.height, 'the tab is a 48 px touch target').toBeGreaterThanOrEqual(48);
      await page.goBack();
      await expectPage(page, 'Read');
      await page.goBack();
      await expectPage(page, 'Projects');
      await page.goForward();
      await expectPage(page, 'Read');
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

    test('"Open the full Studio" starts the desktop and holds for this browser tab only', async ({ page, context }) => {
      const boot = await mockBackend(page);
      await page.goto('/#/m/decide');
      await expectPage(page, 'Decide');
      await page.getByTestId('mobile-menu-button').tap();
      await page.getByTestId('mobile-open-full-studio').tap();
      await expect(page.getByTestId('app-shell')).toBeVisible();
      await expect(page.getByTestId('mobile-root')).toHaveCount(0);
      await expect(page).not.toHaveURL(/#\/m\//);
      await expect.poll(() => boardTraffic(boot).length, { message: 'the desktop loads the board' }).toBeGreaterThan(0);
      expect(boot.errors).toEqual([]);

      // The same tab keeps the desktop, a new visit opens the phone view.
      await page.goto('/');
      await expect(page.getByTestId('app-shell')).toBeVisible();
      await expect(page.getByTestId('mobile-root')).toHaveCount(0);
      const visit = await context.newPage();
      const again = await mockBackend(visit);
      await visit.goto('/');
      await expectPage(visit, TODAY);
      expect(boardTraffic(again)).toEqual([]);
      expect(again.errors).toEqual([]);
    });
  });
}

/** Notes whether the desktop was in the page at any moment since the start of the document. */
async function watchDesktop(page: Page): Promise<() => Promise<boolean>> {
  await page.addInitScript(() => {
    if (window !== window.top) return;
    const look = () => { if (document.querySelector('[data-testid="app-shell"]')) (window as unknown as { desktop: boolean }).desktop = true; };
    new MutationObserver(look).observe(document, { childList: true, subtree: true });
  });
  return () => page.evaluate(() => (window as unknown as { desktop?: boolean }).desktop === true);
}

/** Goal and document details have no fixture here; their pages say so without a page error. */
async function mockMissingDetails(page: Page): Promise<void> {
  for (const missing of [/\/team-members\/brief\/goals\//, /\/api\/projects\/[^/]+\/workbenches\//])
    await page.route(missing, route => route.fulfill({ status: 404, contentType: 'application/json', body: '{}' }));
}

for (const [name, viewport] of [['upright', PHONES[0]], ['turned', TURNED]] as const) {
  test.describe(`addresses on a phone, ${name}`, () => {
    test.use({ viewport, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

    for (const [address, title, route] of [
      ['/', TODAY, '/m/today'], ['/#/board', TODAY, '/m/today'], ['/#/projects/alpha/wiki?page=a.md', TODAY, '/m/today'],
      ['/#/workspace/settings/tokens&filters=x', TODAY, '/m/today&filters=x'],
      ['/m', TODAY, '/m/today'], ['/m/read', 'Read', '/m/read'], ['/m/unknown', TODAY, '/m/today'],
    ] as const) {
      test(`${address} opens the phone view and never the desktop`, async ({ page }) => {
        const boot = await mockBackend(page);
        const desktopSeen = await watchDesktop(page);
        await page.goto(address);
        await expectPage(page, title);
        await expect(page).toHaveURL(url => url.pathname + url.hash === `/#${route}`);
        await expectNoHorizontalOverflow(page, address);
        await page.waitForTimeout(500);
        expect(await desktopSeen()).toBe(false);
        expect(boardTraffic(boot), 'board, task list or live board connection').toEqual([]);
        expect(boot.errors).toEqual([]);
      });
    }

    test('a goal and a document open their phone page', async ({ page }) => {
      const boot = await mockBackend(page);
      await mockMissingDetails(page);
      await page.goto('/#/goals/PROJ-1/ALPHA-G1');
      await expect(page).toHaveURL(/\/#\/m\/team\/goal\/PROJ-1\/ALPHA-G1$/);
      await expect(page.getByTestId('mobile-root')).toBeVisible();
      // Over the open phone view only the hash changes.
      await page.goto('/#/projects/PROJ-1/workbenches/two-servers');
      await expect(page).toHaveURL(/\/#\/m\/read\/PROJ-1\/two-servers$/);
      await load(page, '/#/projects/PROJ-1/workbenches/two-servers');
      await expect(page).toHaveURL(/\/#\/m\/read\/PROJ-1\/two-servers$/);
      await expect(page.getByTestId('mobile-root')).toBeVisible();
      expect(boardTraffic(boot)).toEqual([]);
      expect(boot.errors).toEqual([]);
    });

    test('a decision record keeps its address', async ({ page }) => {
      await mockBackend(page);
      await page.goto('/#/decisions/DEC-ALPHA-1');
      await expect(page.getByTestId('app-shell')).toBeVisible();
      await expect(page.getByTestId('mobile-root')).toHaveCount(0);
      await expect(page).toHaveURL(/#\/decisions\/DEC-ALPHA-1/);
    });

    test('the old choice of this device has no effect and is removed', async ({ page }) => {
      await mockBackend(page);
      await page.goto('/#/decisions/DEC-ALPHA-1');
      await page.evaluate(key => localStorage.setItem(key, '1'), FULL_STUDIO_KEY);
      await page.goto('/');
      await expectPage(page, TODAY);
      expect(await page.evaluate(key => localStorage.getItem(key), FULL_STUDIO_KEY)).toBeNull();
    });

    for (const theme of ['light', 'dark'] as const) {
      test(`picture of /m in ${theme}`, async ({ page }) => {
        await mockBackend(page);
        await setTheme(page, theme);
        await page.goto('/m');
        await expectPage(page, TODAY);
        await expect(page.getByTestId('today-goals-heading')).toBeVisible();
        await capture(page, `short-address-${viewport.width}x${viewport.height}--${theme}`);
      });
    }
  });
}

test('turning the phone does not switch the view', async ({ browser }) => {
  const context = await browser.newContext({ viewport: PHONES[0], hasTouch: true, isMobile: true });
  const page = await context.newPage();
  await mockBackend(page);
  await page.goto('/');
  await expectPage(page, TODAY);
  await page.setViewportSize(TURNED);
  await page.waitForTimeout(300);
  await expectPage(page, TODAY);
  await expect(page.getByTestId('app-shell')).toHaveCount(0);
  await context.close();
});

test.describe('tablet', () => {
  test.use({ viewport: { width: 820, height: 1180 }, hasTouch: true, isMobile: true });

  test('/ opens the desktop', async ({ page }) => {
    await mockBackend(page);
    await page.goto('/');
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await expect(page.getByTestId('mobile-root')).toHaveCount(0);
  });
});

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
    await expect(page.getByTestId('mobile-tab-team')).toBeInViewport();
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
    await expectPage(page, TODAY);
    await expect(page).toHaveURL(/#\/m\/today$/);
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

  test('/m opens the phone view with one page load and one history entry', async ({ page }) => {
    const boot = await mockBackend(page);
    const documents: string[] = [];
    page.on('request', request => { if (request.isNavigationRequest() && request.frame() === page.mainFrame()) documents.push(request.url()); });
    await page.goto('about:blank');
    const before = await page.evaluate(() => history.length);
    await page.goto('/m?lang=en');
    await expectPage(page, TODAY);
    await expect(page).toHaveURL(url => url.pathname + url.search + url.hash === '/?lang=en#/m/today');
    expect(documents.filter(url => url.startsWith('http'))).toHaveLength(1);
    expect(await page.evaluate(() => history.length)).toBe(before + 1);
    expect(boardTraffic(boot)).toEqual([]);
    expect(boot.errors).toEqual([]);
    await capture(page, 'short-address-desktop--light');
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
    await page.goto('/m/read');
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
      await page.goto('/#/m/team/member/prs_quinn');
      await expect(page.getByTestId('mobile-page-team-member')).toBeVisible();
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

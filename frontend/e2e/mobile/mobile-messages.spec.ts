import { expect, test, type Page, type Route } from '@playwright/test';
import { PHONES, expectFixedHeadingFits, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5447: push messages in the phone menu. The browser side is a stubbed
 * `PushManager` behind a stubbed service worker; it keeps its subscription in
 * local storage, so it survives a reload like a real one. The routes under
 * `/api/operator/push` are stubbed and keep one phone.
 *
 * Screenshots go to `JOB_RESULTS_DIR/mobile-messages/`.
 */

const capture = phoneCapture('mobile-messages');
const IPHONE = 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1';
const ANDROID = 'Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Mobile Safari/537.36';
const PUBLIC_KEY = Buffer.from(Array.from({ length: 65 }, (_, index) => index + 1)).toString('base64url');
const SUBSCRIPTION = 'test.push.endpoint';
const QUIET = { from: '22:00', to: '07:00', enabled: true };

test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', userAgent: ANDROID });

type Permission = 'default' | 'granted' | 'denied';

/** What the person answers when the browser asks, and what the browser remembers. */
async function stubBrowser(page: Page, permission: Permission = 'default', answer: Permission = 'granted'): Promise<void> {
  await page.addInitScript(({ stored, first, reply }) => {
    if (window !== window.top) return;
    const permissionNow = () => localStorage.getItem('test.push.permission') ?? first;
    const subscription = (endpoint: string) => ({
      endpoint, options: {},
      toJSON: () => ({ endpoint, keys: { p256dh: 'phone-key', auth: 'phone-auth' } }),
      unsubscribe: () => {
        localStorage.removeItem(stored);
        (window as unknown as { pushLog: string[] }).pushLog.push('unsubscribe');
        return Promise.resolve(true);
      },
    });
    const pushManager = {
      getSubscription: () => {
        const endpoint = localStorage.getItem(stored);
        return Promise.resolve(endpoint ? subscription(endpoint) : null);
      },
      subscribe: () => {
        if (permissionNow() === 'default') localStorage.setItem('test.push.permission', reply);
        if (permissionNow() !== 'granted') return Promise.reject(new DOMException('refused', 'NotAllowedError'));
        const endpoint = localStorage.getItem(stored) ?? `https://push.example/${Date.now()}`;
        localStorage.setItem(stored, endpoint);
        return Promise.resolve(subscription(endpoint));
      },
    };
    const registration = { pushManager, active: null, addEventListener: () => undefined };
    const container = Object.assign(new EventTarget(), {
      controller: { postMessage: () => undefined }, ready: Promise.resolve(registration),
      register: () => Promise.resolve(registration), getRegistration: () => Promise.resolve(registration),
      getRegistrations: () => Promise.resolve([registration]),
    });
    Object.assign(window, { pushLog: [] });
    Object.defineProperty(navigator, 'serviceWorker', { configurable: true, value: container });
    Object.defineProperty(Notification, 'permission', { configurable: true, get: permissionNow });
  }, { stored: SUBSCRIPTION, first: permission, reply: answer });
}

interface Phone { id: string; name: string; mode: string; quietTime: typeof QUIET; timeZone: string; current: boolean }
interface Server {
  phone: Phone | null;
  /** The next registrations are refused. */
  refuse: boolean;
  signOutFails: boolean;
  readonly calls: { method: string; path: string; body: Record<string, unknown> | null }[];
  readonly errors: string[];
}

async function studio(page: Page): Promise<Server> {
  const boot = await mockBackend(page, { networked: true });
  const server: Server = { phone: null, refuse: false, signOutFails: false, calls: [], errors: boot.errors };
  const record = (route: Route) => server.calls.push({
    method: route.request().method(), path: new URL(route.request().url()).pathname, body: route.request().postDataJSON() as Record<string, unknown> | null,
  });
  await page.route('**/api/auth/status', route => json(route, {
    profile: 'networked', bootstrapRequired: false, authenticated: true,
    user: { id: 'u-owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [], disabled: false, mustChangePassword: false, hasFactor: true },
  }));
  await page.route('**/api/auth/logout', route => {
    record(route);
    return server.signOutFails ? route.fulfill({ status: 500, body: '' }) : json(route, null);
  });
  await page.route('**/api/operator/push', route => json(route, { publicKey: PUBLIC_KEY, devices: server.phone ? [server.phone] : [] }));
  await page.route('**/api/operator/push/devices/**', route => {
    record(route);
    const call = server.calls.at(-1)!;
    if (call.method === 'DELETE') {
      server.phone = null;
      return route.fulfill({ status: 204 });
    }
    if (call.method === 'POST') return route.fulfill({ status: 204 });
    if (server.refuse) return route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"broken"}' });
    const { name, mode, quietTime, timeZone } = call.body as unknown as Phone;
    server.phone = { id: 'phone-1', name, mode, quietTime, timeZone, current: true };
    return json(route, server.phone);
  });
  return server;
}

const subscribed = (page: Page) => page.evaluate(key => localStorage.getItem(key), SUBSCRIPTION);
const menuState = (page: Page) => page.getByTestId('mobile-messages-state');
const lastPut = (server: Server) => server.calls.filter(call => call.method === 'PUT').at(-1)?.body;

async function openMessages(page: Page, address = '/#/m/decide'): Promise<void> {
  await load(page, address);
  await page.getByTestId('mobile-menu-button').tap();
  await page.getByTestId('mobile-messages').tap();
}

test('a 120-character word fits the messages heading at both phone widths', async ({ page }) => {
  await stubBrowser(page);
  await studio(page);
  await openMessages(page);
  await expectFixedHeadingFits(page.getByRole('dialog', { name: 'Messages' }).getByRole('heading', { level: 2 }));
});

test('switches messages on with two taps, changes them, sends a test and switches them off', async ({ page }) => {
  await stubBrowser(page);
  const server = await studio(page);
  await load(page, '/#/m/decide');
  await page.getByTestId('mobile-menu-button').tap();
  await expect(menuState(page)).toHaveText('Off');
  expect(server.calls, 'nothing is registered before the tap').toEqual([]);
  await page.getByTestId('mobile-messages').tap();
  await expect(page.getByTestId('messages-off')).toHaveText('Agent Studio tells you when a question waits or a card is stuck.');
  await page.getByTestId('messages-switch-on').tap();
  await expect(page.getByTestId('messages-on')).toBeVisible();
  await expect(menuState(page)).toHaveText('On');
  const endpoint = await subscribed(page);
  expect(lastPut(server)).toEqual({
    endpoint, p256dh: 'phone-key', auth: 'phone-auth', name: 'Android phone', mode: 'question', quietTime: QUIET,
    timeZone: await page.evaluate(() => Intl.DateTimeFormat().resolvedOptions().timeZone),
  });

  await page.getByTestId('messages-mode-number').tap();
  await expect.poll(() => server.phone?.mode).toBe('number');
  await page.getByTestId('messages-from').fill('21:30');
  await page.getByTestId('messages-from').blur();
  await expect.poll(() => server.phone?.quietTime).toEqual({ ...QUIET, from: '21:30' });
  await page.getByTestId('messages-from').fill('07:00');
  await page.getByTestId('messages-from').blur();
  await expect(page.getByTestId('messages-same-times')).toBeVisible();
  await page.getByTestId('messages-from').fill('23:00');
  await page.getByTestId('messages-from').blur();
  await expect(page.getByTestId('messages-same-times')).toHaveCount(0);
  await page.getByTestId('messages-quiet').tap();
  await expect.poll(() => server.phone?.quietTime).toEqual({ from: '23:00', to: '07:00', enabled: false });
  await expect(page.getByTestId('messages-to')).toBeDisabled();

  await page.getByTestId('messages-test').tap();
  await expect(page.getByTestId('messages-tested')).toHaveText('Sent. It arrives in a few seconds.');
  expect(server.calls.at(-1)).toMatchObject({ method: 'POST', path: '/api/operator/push/devices/phone-1/test' });

  // The settings are still there after a new start, and nothing is registered twice.
  const calls = server.calls.length;
  await openMessages(page);
  await expect(page.getByTestId('messages-mode-number')).toHaveAttribute('aria-pressed', 'true');
  expect(server.calls).toHaveLength(calls);

  await page.getByTestId('messages-switch-off').tap();
  await expect(page.getByTestId('messages-switch-on')).toBeVisible();
  expect(await subscribed(page)).toBeNull();
  expect(server.phone).toBeNull();

  // Back closes the sheet, then the menu.
  await page.goBack();
  await expect(page.getByTestId('messages-switch-on')).toHaveCount(0);
  await expect(menuState(page)).toHaveText('Off');
  await page.goBack();
  await expect(page.getByTestId('mobile-menu')).toHaveCount(0);
  await expect(page).toHaveURL(/#\/m\/decide$/);
  expect(server.errors).toEqual([]);
});

test('a refused registration ends the subscription and offers "Try again"', async ({ page }) => {
  await stubBrowser(page);
  const server = await studio(page);
  server.refuse = true;
  await openMessages(page);
  await page.getByTestId('messages-switch-on').tap();
  await expect(page.getByTestId('messages-failure')).toContainText('That did not work.');
  expect(await subscribed(page)).toBeNull();
  await capture(page, 'failed--light');
  server.refuse = false;
  await page.getByTestId('messages-retry').tap();
  await expect(page.getByTestId('messages-on')).toBeVisible();
  expect(await subscribed(page)).not.toBeNull();
});

test('the person refuses in the browser, and allows messages later in the settings', async ({ page }) => {
  await stubBrowser(page, 'default', 'denied');
  const server = await studio(page);
  await openMessages(page);
  await page.getByTestId('messages-switch-on').tap();
  await expect(page.getByTestId('messages-blocked')).toBeVisible();
  await expect(page.getByTestId('messages-failure')).toHaveCount(0);
  await expect(menuState(page)).toHaveText('Blocked');
  expect(server.calls).toEqual([]);
  await page.evaluate(() => {
    localStorage.setItem('test.push.permission', 'granted');
    document.dispatchEvent(new Event('visibilitychange'));
  });
  await page.getByTestId('messages-switch-on').tap();
  await expect(page.getByTestId('messages-on')).toBeVisible();
});

test.describe('iPhone in Safari', () => {
  test.use({ userAgent: IPHONE });

  test('shows the steps to the home screen first', async ({ page }) => {
    await stubBrowser(page);
    await studio(page);
    await openMessages(page);
    await expect(page.getByTestId('messages-needs-install')).toContainText('On the iPhone this works from the home screen. Add the app there first.');
    await expect(page.getByTestId('messages-needs-install').getByRole('listitem'))
      .toHaveText(['Open this page in Safari.', 'Tap Share.', 'Tap Add to Home Screen.']);
    await expect(page.getByTestId('messages-switch-on')).toHaveCount(0);
    await expect(menuState(page)).toHaveText('Off');
  });

  test('switches on in the app from the home screen', async ({ page }) => {
    await stubBrowser(page);
    await page.addInitScript(() => Object.defineProperty(navigator, 'standalone', { value: true }));
    const server = await studio(page);
    await openMessages(page);
    await page.getByTestId('messages-switch-on').tap();
    await expect(page.getByTestId('messages-on')).toBeVisible();
    expect(server.phone?.name).toBe('iPhone');
  });
});

test('registers a renewed endpoint once at the start, and removes a phone without a subscription', async ({ page }) => {
  await stubBrowser(page);
  const server = await studio(page);
  await openMessages(page);
  await page.getByTestId('messages-switch-on').tap();
  await expect(page.getByTestId('messages-on')).toBeVisible();
  server.calls.length = 0;
  await page.evaluate(key => localStorage.setItem(key, 'https://push.example/renewed'), SUBSCRIPTION);
  await page.reload();
  await expect.poll(() => server.calls.map(call => [call.method, call.body?.['endpoint']])).toEqual([['PUT', 'https://push.example/renewed']]);
  server.calls.length = 0;
  await page.evaluate(key => localStorage.removeItem(key), SUBSCRIPTION);
  await page.reload();
  await expect.poll(() => server.calls.map(call => call.method)).toEqual(['DELETE']);
});

test('signing out ends the subscription first; a failed sign-out brings the messages back', async ({ page }) => {
  await stubBrowser(page);
  const server = await studio(page);
  await openMessages(page);
  await page.getByTestId('messages-switch-on').tap();
  await expect(page.getByTestId('messages-on')).toBeVisible();
  await page.goBack();
  server.signOutFails = true;
  await page.getByTestId('mobile-sign-out').tap();
  await expect(page.getByTestId('mobile-sign-out-failed')).toBeVisible();
  await expect.poll(() => subscribed(page)).not.toBeNull();
  await expect(menuState(page)).toHaveText('On');

  server.signOutFails = false;
  let atSignOut: string | null = 'not asked';
  await page.route('**/api/auth/logout', async route => {
    atSignOut = await subscribed(page);
    await json(route, null);
  });
  await page.getByTestId('mobile-sign-out').tap();
  await expect(page.getByTestId('auth-gate')).toBeVisible();
  expect(atSignOut, 'the subscription was gone when the session ended').toBeNull();
  expect(await page.evaluate(() => localStorage.getItem('atp.studio.mobile.messages'))).toBeNull();
});

test('the address of an answered question opens the list and says so once', async ({ page }) => {
  await stubBrowser(page);
  await studio(page);
  await load(page, '/#/m/decide/' + encodeURIComponent('decision-card.opened|PROJ-1|ALPHA-1'));
  await expect(page.getByTestId('decide-already-answered')).toHaveText('This question is already answered.');
  await expect(page).toHaveURL(/#\/m\/decide$/);
  await expect(page.getByTestId('mobile-tabs')).toBeVisible();
  await capture(page, 'already-answered--light');
  await page.getByTestId('mobile-tab-read').tap();
  await page.getByTestId('mobile-tab-decide').tap();
  await expect(page.getByTestId('mobile-page-decide')).toBeVisible();
  await expect(page.getByTestId('decide-already-answered')).toHaveCount(0);
});

test('the app icon shows the number of the Decide tab', async ({ page }) => {
  await page.addInitScript(() => {
    const shown: number[] = [];
    Object.assign(window, { shown });
    Object.assign(navigator, {
      setAppBadge: (count: number) => { shown.push(count); return Promise.resolve(); },
      clearAppBadge: () => { shown.push(0); return Promise.resolve(); },
    });
  });
  await studio(page);
  const wait = (id: string, group: string) => ({
    occurrenceId: id, subjectKind: 'card', subjectKey: id, group, title: id, shortText: id, waitingSince: '2026-12-27T08:00:00Z',
  });
  await page.route('**/api/operator/attention/brief', route => json(route,
    { counts: {}, items: [wait('q1', 'questions'), wait('a1', 'accept'), wait('s1', 'stuck')], unread: 0 }));
  await load(page, '/#/m/decide');
  await expect(page.getByTestId('mobile-tab-decide').locator('.count-badge')).toHaveText('2');
  await expect.poll(() => page.evaluate(() => (window as unknown as { shown: number[] }).shown.at(-1))).toBe(2);
});

for (const theme of ['light', 'dark'] as const) {
  test.describe(`screenshots in ${theme}`, () => {
    const shot = async (page: Page, state: string, testId: string) => {
      await expect(page.getByTestId(testId)).toBeVisible();
      await expectNoHorizontalOverflow(page, state);
      await capture(page, `${state}--${theme}`);
    };

    test('off, on and the menu', async ({ page }) => {
      await stubBrowser(page);
      await setTheme(page, theme);
      await studio(page);
      await openMessages(page);
      await shot(page, 'off', 'messages-off');
      await page.getByTestId('messages-switch-on').tap();
      await shot(page, 'on', 'messages-on');
      await page.goBack();
      await shot(page, 'menu', 'mobile-messages');
    });

    test('blocked', async ({ page }) => {
      await stubBrowser(page, 'denied');
      await setTheme(page, theme);
      await studio(page);
      await openMessages(page);
      await shot(page, 'blocked', 'messages-blocked');
    });

    test('unavailable', async ({ page }) => {
      await stubBrowser(page);
      await page.addInitScript(() => { delete (window as unknown as Record<string, unknown>)['PushManager']; });
      await setTheme(page, theme);
      await studio(page);
      await openMessages(page);
      await shot(page, 'unavailable', 'messages-unavailable');
    });

    test.describe('iPhone', () => {
      test.use({ userAgent: IPHONE });
      test('needs-install', async ({ page }) => {
        await stubBrowser(page);
        await setTheme(page, theme);
        await studio(page);
        await openMessages(page);
        await shot(page, 'needs-install', 'messages-needs-install');
      });
    });
  });
}

import { expect, request, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { basename, join } from 'node:path';
import { setTheme } from '../helpers/theme';
import { totp } from '../helpers/totp';

const syncPath = '/api/magazine/owner-notifications';
const articlePath = '/api/magazine/installation/owner-brief';
const resultDir = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'magazine-owner-notification');

test('an owner receives the missed request on reconnect and dismissal survives another browser', async ({ browser, page }) => {
  test.setTimeout(150_000);
  const workspace = process.env.PW_E2E_WORKSPACE;
  const baseURL = process.env.PW_BASE_URL;
  expect(workspace).toBeTruthy();
  expect(baseURL).toMatch(/^https:/);
  mkdirSync(resultDir, { recursive: true });

  const username = 'magazine-owner';
  const password = ['ocean', 'birch', 'trail', '2026'].join('-');
  const publisher = await request.newContext({ baseURL, ignoreHTTPSErrors: true, extraHTTPHeaders: {
    'X-Client-Id': 'local-default', 'Sec-Fetch-Site': 'same-origin',
  } });
  try {
    const bootstrap = await publisher.post('/api/auth/bootstrap', {
      data: { username, displayName: 'Magazine owner', password, bootstrapCode: `${basename(workspace!)}-owner-code` },
    });
    expect(bootstrap.ok()).toBe(true);
    const headers = { 'X-CSRF-Token': (await bootstrap.json()).csrfToken };
    const enrollment = await publisher.post('/api/auth/totp/start', { headers });
    expect(enrollment.ok()).toBe(true);
    const confirm = await publisher.post('/api/auth/totp/confirm', {
      headers, data: { code: totp((await enrollment.json()).secret) },
    });
    expect(confirm.ok()).toBe(true);
    const { recoveryCodes } = await confirm.json();

    const asks = ['budget', 'schedule'].map(id => ({
      id, headline: `Approve the ${id}`, importance: 96, howDerived: 'Editorial assessment.',
      evidence: ['Synthetic evidence.'], proposal: `Approve the ${id}.`, needsOwner: true,
    }));
    const article = { title: 'Owner brief', summary: 'Two requests for the owner.', body: '## Evidence', kind: 'report', items: asks };
    await page.goto('/#/feed');
    await expect(page.getByTestId('auth-gate').getByRole('heading', { name: 'Sign in' })).toBeVisible();
    expect((await publisher.put(articlePath, { headers, data: article })).status()).toBe(201);
    expect((await publisher.put(articlePath, {
      headers: { ...headers, 'If-Match': '"1"' }, data: { ...article, title: 'Owner brief, corrected' },
    })).status()).toBe(200);

    async function signIn(target: Page, code: string): Promise<void> {
      const gate = target.getByTestId('auth-gate');
      await gate.getByLabel('Username').fill(username);
      await gate.getByLabel('Password').fill(password);
      await gate.getByLabel('Authenticator or recovery code').fill(code);
      await gate.getByRole('button', { name: 'Sign in', exact: true }).click();
      await expect(gate).toHaveCount(0, { timeout: 30_000 });
    }
    const matchesSync = (url: string) => new URL(url).pathname === syncPath;
    // Lose the first response after the real server commits its lease.
    await page.route(`**${syncPath}`, async route => {
      const response = await route.fetch();
      expect(response.ok()).toBe(true);
      await route.abort('internetdisconnected');
    }, { times: 1 });
    await Promise.all([
      page.waitForEvent('requestfailed', { predicate: req => matchesSync(req.url()), timeout: 45_000 }),
      signIn(page, recoveryCodes[0]),
    ]);
    await expect(page.getByTestId('magazine-notification-open')).toHaveCount(0);
    const recovered = page.waitForResponse(response => matchesSync(response.url()) && response.ok(), { timeout: 10_000 });
    await page.evaluate(() => window.dispatchEvent(new Event('online')));
    await recovered;

    const toast = page.getByTestId('notification-warning').filter({ hasText: 'Magazine request' });
    await expect(toast).toHaveCount(1, { timeout: 30_000 });
    await expect(toast.getByTestId('notification-message')).toHaveText('Owner brief');
    const feed = page.getByTestId('orchestrator-feed-entry').filter({ hasText: 'Owner attention: Owner brief' });
    await expect(feed).toHaveCount(1, { timeout: 30_000 });
    await expect(feed.getByTestId('orchestrator-entry-magazine')).toHaveText('Revision 1');

    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await expect(toast.getByTestId('magazine-notification-open')).toBeInViewport();
        await page.screenshot({ path: join(resultDir, `owner-notification-${width}-${theme}.png`), animations: 'disabled' });
      }
    }

    await toast.getByTestId('magazine-notification-open').click();
    await expect(page).toHaveURL(/#\/magazine\/installation\/owner-brief\/1/);
    await expect(page.getByTestId('magazine-article')).toContainText('Revision 1 of 2', { timeout: 30_000 });
    await expect(toast).toHaveCount(0);
    await page.screenshot({ path: join(resultDir, 'opened-revision.png'), animations: 'disabled' });

    expect((await publisher.put(articlePath, {
      headers: { ...headers, 'If-Match': '"2"' },
      data: { ...article, title: 'Updated owner request', items: [{ ...asks[0], proposal: 'Choose a new supplier.' }, asks[1]] },
    })).status()).toBe(200);
    await page.evaluate(() => window.dispatchEvent(new Event('online')));
    await expect(toast.getByTestId('notification-message')).toHaveText('Updated owner request', { timeout: 30_000 });
    await toast.getByTestId('magazine-notification-dismiss').click();
    await expect(toast).toHaveCount(0);

    const other = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const next = await other.newPage();
      await next.goto('/#/feed');
      const [synced] = await Promise.all([
        next.waitForResponse(response => matchesSync(response.url()) && response.ok(), { timeout: 45_000 }),
        signIn(next, recoveryCodes[1]),
      ]);
      expect(await synced.json()).toEqual({ notices: [] });
      await expect(next.getByTestId('magazine-notification-open')).toHaveCount(0);
      await expect(next.getByTestId('orchestrator-feed-entry').filter({ hasText: 'Owner attention: Updated owner request' }))
        .toHaveCount(1, { timeout: 30_000 });
    } finally {
      await other.close();
    }
  } finally {
    await publisher.dispose();
  }
});

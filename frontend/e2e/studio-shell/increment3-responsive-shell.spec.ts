import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';

const routes = [
  { path: 'overview', title: 'Overview' },
  { path: 'board', title: 'Board' },
  { path: 'decision-desk', title: 'Decisions' },
] as const;
const results = resolve(process.env['JOB_RESULTS_DIR'] ?? 'test-results', 'responsive-shell');
const controls = [
  'studio-nav-menu', 'studio-project-picker-trigger', 'studio-titlebar-auto-toggle', 'studio-global-search-trigger',
  'studio-live-deploy', 'studio-deploy-state', 'studio-titlebar-defaults', 'studio-titlebar-theme',
  'session-manager-toggle', 'studio-titlebar-account', 'studio-attention-trigger', 'studio-topbar-more',
];

async function bounds(locator: Locator) {
  const box = await locator.boundingBox();
  if (!box) throw new Error('Expected a visible element');
  return { ...box, right: box.x + box.width, bottom: box.y + box.height };
}

async function checkHeader(page: Page, width: number) {
  const visible = [];
  for (const id of controls) {
    const control = page.getByTestId(id);
    if (await control.isVisible()) visible.push({ id, ...await bounds(control) });
  }
  for (const [index, a] of visible.entries()) {
    expect.soft(a.x, a.id).toBeGreaterThanOrEqual(0);
    expect.soft(a.right, a.id).toBeLessThanOrEqual(width);
    for (const b of visible.slice(index + 1)) {
      const intersects = a.x < b.right && b.x < a.right && a.y < b.bottom && b.y < a.bottom;
      expect.soft(intersects, `${a.id} overlaps ${b.id}`).toBe(false);
    }
  }
}

function quotaFixture() {
  const day = 86_400_000;
  const at = (days: number) => new Date(Date.now() + days * day).toISOString();
  const subscription = (cliId: string, key: string, fetched: number, reset: number, usedPct: number) => ({
    cliId, subscriptionKey: key, primary: fetched === 0,
    plan: null, source: null, fetchedAt: at(fetched), ttlSeconds: 600,
    suspicious: false, suspiciousReason: null, probeFailedAt: fetched < 0 ? at(0) : null,
    limited: false, limitedReason: null,
    availability: { status: 'complete', observedAt: at(fetched), ttlSeconds: 600 },
    windows: [{
      id: `${key}/weekly`, label: 'Weekly', usedPct, resetAtUtc: at(reset),
      resetLabel: null, suspiciousReason: null,
    }],
  });
  return { runs: [], slotPools: [], cost: null, clis: [
    subscription('claude', 'current-one', 0, 3, 60),
    subscription('codex', 'current-two', 0, 4, 25),
    subscription('claude', 'retired-one', -15, -13, 98),
    subscription('codex', 'retired-two', -12, -9, 97),
  ] };
}

test.use({ reducedMotion: 'reduce', trace: 'off', video: 'off' });

for (const theme of ['light', 'dark']) {
  for (const width of [390, 1440]) {
    const height = width === 390 ? 844 : 900;
    test(`keeps Studio chrome usable at ${width}×${height} in ${theme}`, async ({ page }) => {
      test.skip(process.env['PW_E2E_PROFILE'] !== 'demo', 'Uses the isolated demo stack.');
      test.setTimeout(60_000);
      mkdirSync(results, { recursive: true });
      const pageErrors: string[] = [];
      page.on('pageerror', error => pageErrors.push(error.message));
      await page.setViewportSize({ width, height });
      await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
      // Disconnect the real hub path while leaving the demo HTTP data available.
      await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ status: 503 }));
      await page.route('**/api/usage/cockpit**', route => route.fulfill({ json: quotaFixture() }));
      await page.route('**/api/develop-states', route => route.fulfill({
        json: [{ project: 'Demo App', developState: 'green', lastGreenSha: 'a'.repeat(40) }],
      }));

      for (const { path, title: viewTitle } of routes) {
        await page.goto(`/#/${path}`);
        const title = page.getByTestId('studio-view-title');
        const banner = page.getByTestId('offline-banner');
        const topbar = page.getByTestId('studio-titlebar');
        const footer = page.getByTestId('studio-statusbar');
        const nav = page.getByTestId('studio-nav-overview');
        // AGT-5402: the desktop live state button carries develop; the phone keeps the gate in More.
        const gate = page.getByTestId(width === 390 ? 'studio-deploy-state' : 'studio-live-state');
        await expect(title).toBeVisible();
        await expect(title).toContainText(new RegExp(viewTitle, 'i'));
        await expect(banner).toBeVisible();
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        if (width === 390) {
          await expect(gate).toContainText('Develop green');
          await expect(gate).toBeHidden();
        } else {
          await expect(gate).toBeVisible();
          await expect(gate).toHaveAttribute('data-tone', 'success');
        }
        const blockedAction = page.getByRole('status').filter({
          has: page.getByTestId('notification-title').filter({ hasText: 'Action blocked' }),
        });
        if (await blockedAction.isVisible()) await blockedAction.getByTestId('notification-close').click();
        if (path === 'decision-desk') {
          await expect(page.getByTestId('decision-question')).toBeVisible();
          await expect(page.getByText('Recommendation', { exact: true })).toBeVisible();
        }
        await page.evaluate(() => document.fonts.ready);
        await page.screenshot({ path: resolve(results, `${path}-${width}x${height}-${theme}.png`) });

        await checkHeader(page, width);
        expect.soft(await topbar.evaluate(element => element.scrollWidth)).toBeLessThanOrEqual(width);
        expect.soft((await bounds(footer)).height).toBeLessThanOrEqual(48);
        expect.soft((await bounds(banner)).y).toBeGreaterThanOrEqual((await bounds(topbar)).bottom - 1);
        expect.soft((await bounds(title)).y).toBeGreaterThanOrEqual((await bounds(banner)).bottom);
        if (width === 390) await page.getByTestId('studio-nav-menu').click();
        await expect(nav).toBeVisible();
        // Click hit-testing proves the drawer or desktop nav can be used with the banner present.
        await nav.click({ trial: true });
        if (width === 390) await page.keyboard.press('Escape');
      }

      if (width === 390) {
        const more = page.getByTestId('studio-topbar-more');
        await expect(page.getByTestId('studio-global-search-trigger')).toBeHidden();
        await more.click();
        await expect(page.getByTestId('studio-global-search-trigger')).toBeVisible();
        await expect(page.getByTestId('studio-titlebar-defaults')).toBeVisible();
        await expect(page.getByTestId('studio-titlebar-theme')).toBeVisible();
        await expect(page.getByTestId('studio-deploy-state')).toBeVisible();
        await page.screenshot({ path: resolve(results, `more-controls-${width}x${height}-${theme}.png`) });
        await page.keyboard.press('Escape');
        await expect(more).toBeFocused();
        await expect(page.getByTestId('studio-global-search-trigger')).toBeHidden();
        await more.click();
        await page.getByTestId('studio-global-search-trigger').click();
        await expect(page.getByTestId('global-search-input')).toBeFocused();
        await page.keyboard.press('Escape');
        await expect(more).toBeFocused();
      }

      const status = page.getByTestId(width === 390 ? 'status-bar-summary' : 'status-bar-stale');
      if (width === 1440) {
        await expect(status).toHaveAccessibleName('Two accounts have only old quota readings.');
      } else {
        await expect(status).toContainText('2 stale');
        await expect(status).toContainText('2 recoveries');
        await expect(status).toContainText('Review idle');
        await expect(status).toContainText('40% left');
      }
      await expect(page.getByTestId('status-bar-stale-details')).toBeHidden();
      await status.click();
      await expect(page.getByTestId('footer-usage-claude')).toHaveCount(1);
      await expect(page.getByTestId('footer-usage-codex')).toHaveCount(1);
      const stale = page.getByTestId('status-bar-stale-details');
      await expect(stale.getByRole('listitem')).toHaveCount(2);
      await expect(stale).toContainText('Probe failed');
      if (width === 390) {
        await expect(page.getByTestId('crash-recovery-entry')).toBeVisible();
        await expect(page.getByTestId('footer-usage-claude')).toBeVisible();
      }
      await page.screenshot({ path: resolve(results, `status-details-${width}x${height}-${theme}.png`) });
      await page.keyboard.press('Escape');
      await expect(stale).toBeHidden();
      await expect(status).toBeFocused();
      expect(pageErrors).toEqual([]);
    });
  }
}

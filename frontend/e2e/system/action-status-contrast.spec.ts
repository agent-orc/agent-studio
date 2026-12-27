import { expect, test } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { contrastRatio } from '../helpers/contrast';
import { sampleColours, setTheme } from '../helpers/theme';

const output = process.env.JOB_RESULTS_DIR ?? 'test-results/action-status-contrast';

for (const theme of ['light', 'dark'] as const) {
  test(`action and status contrast on painted surfaces in ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.route('**/api/operator/attention', route => route.fulfill({ status: 503, json: {} }));
    await page.route('**/api/host/filesystems', route => route.fulfill({ json: {
      host: 'studio-api', observedAt: new Date().toISOString(), level: 'warning',
      reason: 'Instance data is low on space.', filesystems: [],
    } }));
    // Both registry and disk reads can update the same machine in either order.
    await page.route('**/api/clients', route => route.fulfill({ json: [{
      id: 'local-default', displayName: 'Local machine', kind: 'human',
      lastSeenAt: new Date(Date.now() - 120_000).toISOString(),
    }] }));
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({ json: [] }));

    mkdirSync(output, { recursive: true });
    const measurements: { label: string; color: string; bg: string; ratio: number }[] = [];
    async function check(label: string, selector: string, text: string | RegExp = label) {
      const target = page.locator(selector);
      await expect(target).toContainText(text);
      await expect(target).toBeInViewport();
      const { color, bg } = await sampleColours(page, selector);
      const ratio = contrastRatio(color, bg);
      measurements.push({ label, color, bg, ratio });
      expect.soft(ratio, `${label} in ${theme}: ${color} on ${bg}`).toBeGreaterThanOrEqual(4.5);
      return { color, bg };
    }

    await page.goto('/#/workspace/team?tab=manage');
    await setTheme(page, theme);
    await expect(page.getByTestId('team-renew')).toBeEnabled();
    const trigger = '[data-testid="studio-attention-trigger"].attention-control__trigger--active';
    await check('Renew for 7 days', '[data-testid="team-renew"]');
    const partial = await check('Partial', `${trigger} [data-testid="attention-trigger-coverage"][data-tone="warning"] .status-indicator__label`);
    // AGT-5402: the button shows only Needs you and its count; notices sit in its panel.
    const label = await check('Needs you', `${trigger} .attention-control__label`);
    expect(label.color).not.toBe(partial.color);
    await check('Needs you count', `${trigger} [data-testid="studio-attention-count"]`, /^\d+$/);
    await page.screenshot({ path: join(output, `team-390-${theme}--mocked.png`) });
    await page.setViewportSize({ width: 1280, height: 900 });
    await page.screenshot({ path: join(output, `team-1280-${theme}--mocked.png`) });

    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto('/#/workspace/settings/execution-hosts');
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
    const row = '[data-testid="remote-host-primary-row"][aria-current="true"][data-status="degraded"]';
    await page.locator(row).scrollIntoViewIfNeeded();
    const degraded = await check('Degraded', `${row} [data-tone="warning"] .status-indicator__label`);
    const role = await sampleColours(page, '[data-testid="remote-host-role-row"]');
    expect(degraded.bg).not.toBe(role.bg);
    await page.screenshot({ path: join(output, `hosts-390-${theme}--mocked.png`) });
    await page.setViewportSize({ width: 1280, height: 900 });
    await page.screenshot({ path: join(output, `hosts-1280-${theme}--mocked.png`) });
    writeFileSync(join(output, `painted-contrast-390-${theme}.json`), JSON.stringify(measurements, null, 2));
  });
}

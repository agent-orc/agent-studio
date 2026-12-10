import { expect, test, type Page } from '@playwright/test';
import { join } from 'node:path';

const entry = '/#operations/traffic?project=memowikis&range=1h&environment=production';
const evidenceDir = process.env['JOB_RESULTS_DIR'];
const round = process.env['HOSTED_OPERATIONS_CAPTURE'] ?? 'operations';

async function capture(page: Page, name: string) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(page.viewportSize()!.width);
  if (evidenceDir) await page.screenshot({ path: join(evidenceDir, `${round}-${name}.png`), fullPage: true });
}

test('traces customer impact to release and checks recovery with scope preserved', async ({ page }) => {
  const consoleErrors: string[] = [];
  page.on('pageerror', error => consoleErrors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()); });
  await page.goto(entry);
  await expect(page.getByRole('heading', { name: 'Production' })).toBeVisible();
  await expect(page.getByRole('row').filter({ hasText: 'Searches' })).toContainText('8.12%');
  await expect(page.getByRole('row').filter({ hasText: 'Reads' })).toContainText('0.00%');
  await page.getByRole('link', { name: '2.7.4 · 13:18 UTC', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Release 2.7.4' })).toBeVisible();
  await page.goBack();
  await page.getByLabel('Time range').selectOption('6h');
  await expect(page.getByRole('row').filter({ hasText: 'Searches' })).toContainText('18,040');
  await page.getByRole('link', { name: 'search-02', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'search-02' })).toBeVisible();
  await expect(page.getByText('1.94 / 2 CPU cores (97%)', { exact: false })).toBeVisible();
  await capture(page, 'replica');
  await page.getByRole('link', { name: 'Release 2.7.4 marker' }).click();
  await expect(page).toHaveURL(/#delivery\/release\/2\.7\.4\?project=memowikis&range=6h&environment=production$/);
  await expect(page.getByRole('heading', { name: 'Release 2.7.4' })).toBeVisible();
  await capture(page, 'release');
  await page.getByRole('link', { name: 'mw-614 · 2.7.4 package and digest in Development' }).click();
  await expect(page.getByText('9d41c2e')).toBeVisible();
  await expect(page.getByText('memo-wiki:2.7.4')).toBeVisible();
  await page.goBack();
  await page.goBack();
  await expect(page.getByLabel('Time range')).toHaveValue('6h');
  await expect(page.getByRole('combobox', { name: 'Environment' })).toHaveValue('production');
  await expect(page.getByLabel('Project')).toHaveValue('memowikis');
  await page.getByRole('link', { name: 'Recovery Restore check failed' }).click();
  await expect(page.getByText('Backup completed')).toBeVisible();
  await expect(page.getByText('Restore verification failed')).toBeVisible();
  for (const fact of ['Recovery point · 13:52 UTC', 'copy-221-eu02', '15 min RPO', '60 min target', 'DB-221', 'OBJ-221', 'CFG-221']) {
    await expect(page.getByText(fact, { exact: false })).toBeVisible();
  }
  await capture(page, 'recovery');
  expect(consoleErrors).toEqual([]);
});

test('keeps source evidence, deduplicates bursts and applies late recovery independently', async ({ page }) => {
  await page.goto(entry);
  await page.getByRole('link', { name: /Inspect incident/ }).click();
  const grouped = page.getByRole('navigation', { name: 'Grouped incidents' });
  await expect(grouped.getByRole('link')).toHaveCount(2);
  await expect(grouped.getByRole('link', { name: /Search Open 4 unique signals · 1 inhibited/ })).toBeVisible();
  await page.getByRole('button', { name: 'Replay duplicate' }).click();
  await expect(grouped.getByRole('link', { name: /Search Open 4 unique signals/ })).toBeVisible();
  await page.getByRole('button', { name: 'Replay late recovery' }).click();
  await expect(grouped.getByRole('link', { name: /Search Recovered 5 unique signals/ })).toBeVisible();
  await expect(grouped.getByRole('link', { name: /Database Open 1 unique signal/ })).toBeVisible();
  await page.getByLabel('Search evidence').fill('tr-274-19');
  await expect(page.getByText('2 receipts shown')).toBeVisible();
  await page.getByText('am-6101', { exact: true }).first().click();
  await expect(page.getByText(/Receipt rx-01/)).toBeVisible();
  await expect(page.getByText('164 s from event to intake')).toBeVisible();
  await expect(page.getByText('0 events · measured zero in the scenario')).toBeVisible();
  await expect(page.getByText(/Stale · last indexed/)).toBeVisible();
  await page.getByLabel('Search evidence').clear();
  await capture(page, 'incident');
  await page.getByRole('link', { name: 'Open follow-up MW-191' }).click();
  await expect(page.getByText('MW-191 · Investigate query queue saturation')).toBeVisible();
  await page.getByRole('link', { name: /Traffic and journeys/ }).click();
  await expect(page.getByRole('img', { name: /returns to baseline by 14:00 UTC/ })).toBeVisible();
});

test('scopes hosting, CI, tokens and shared policy and replaces legacy fragments', async ({ page }) => {
  await page.goto('/#delivery/environments?project=memowikis&environment=production&range=6h');
  await expect(page).toHaveURL(/#delivery\/environment\?project=memowikis&range=6h&environment=production$/);
  await page.getByRole('link', { name: 'deploy-883 · 13:42 UTC' }).click();
  await expect(page.getByText('Serving after attempt')).toBeVisible();
  await expect(page.getByRole('link', { name: '2.7.4', exact: true }).first()).toBeVisible();
  await page.getByRole('link', { name: 'Operations', exact: true }).click();
  await page.getByRole('combobox', { name: 'Environment' }).selectOption('staging');
  await expect(page.getByText('No telemetry source connected')).toBeVisible();
  await expect(page.getByText('Search errors rose', { exact: false })).toHaveCount(0);
  await page.getByLabel('Project').selectOption('field-notes');
  await expect(page.getByText('Page views', { exact: true }).first()).toBeVisible();
  await expect(page.getByText('No backup source', { exact: false })).toBeVisible();
  await page.getByRole('link', { name: 'Development', exact: true }).click();
  await expect(page.getByText('field/notes')).toBeVisible();
  await expect(page.getByText('Coding tokens')).toHaveCount(0);
  await page.goto('/#insights/usage?project=agt');
  await expect(page).toHaveURL(/#development\/source\?project=agt&range=1h$/);
  await expect(page.getByText('Coding tokens')).toBeVisible();
  await expect(page.getByText('Agent slots')).toBeVisible();
  await capture(page, 'agt-development');
  await page.getByRole('link', { name: 'Administration', exact: true }).click();
  await page.getByText('Installation backup policy').click();
  await expect(page.getByText('Protects Studio control-plane metadata', { exact: false })).toBeVisible();
  await expect(page.getByText('Coding tokens')).toHaveCount(0);
  await capture(page, 'administration');
  await page.getByRole('link', { name: 'Operations', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'No environment connected' })).toBeVisible();
  await page.getByRole('link', { name: 'Connect environment' }).click();
  await expect(page.getByRole('heading', { name: 'Connect an environment' })).toBeVisible();
  await page.goto('/#development/artifact/mw-614?project=agt');
  await expect(page).toHaveURL(/#development\/build\/agt-812\?project=agt&range=1h$/);
  await expect(page.getByText('memo-wiki', { exact: false })).toHaveCount(0);
});

for (const colorScheme of ['light', 'dark'] as const) {
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    test(`captures ${colorScheme} at ${viewport.width}px`, async ({ page }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
      await page.setViewportSize(viewport);
      await page.emulateMedia({ colorScheme });
      await page.goto(entry);
      await expect(page.getByRole('heading', { name: 'Traffic and journeys' })).toBeVisible();
      await capture(page, `${colorScheme}-${viewport.width}`);
      if (viewport.width === 390) {
        await page.getByRole('link', { name: 'search-02', exact: true }).click();
        await capture(page, `replica-${colorScheme}-${viewport.width}`);
        await page.getByRole('link', { name: 'Recovery Restore check failed' }).click();
        await capture(page, `recovery-${colorScheme}-${viewport.width}`);
      }
      expect(errors).toEqual([]);
    });
  }
}

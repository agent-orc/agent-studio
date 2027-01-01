import { readStudioHint } from '../helpers/studio-hint';
import { expect, test } from '@playwright/test';
import { common } from '../fixtures/decision-desk';
import { captureDecisionSurface, decisionVersions, releaseDecision, stubDecisionDetail } from '../fixtures/decision-record';
import { setTheme } from '../helpers/theme';

// AGT-4975: the decision detail lists the versions that shaped it, then and today.
test('the decision detail shows each version then and today and opens a kept version', async ({ context, page }, testInfo) => {
  await common(context);
  await stubDecisionDetail(page, true);
  await page.goto(`/#/decisions/${releaseDecision.id}`, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  const section = page.getByTestId('decision-versions');
  await expect(section.getByRole('heading', { name: 'Versions' })).toBeVisible({ timeout: 30_000 });

  const table = section.getByRole('table', { name: 'Versions' });
  await expect(table.getByRole('row')).toHaveCount(decisionVersions.length + 1);
  const team = table.getByRole('row').filter({ hasText: 'ws-demo:PROJ-002' });
  await expect(team).toContainText('v7 · 10.12.');
  await expect(team).toContainText('v9 · 12.12.');
  await expect(team).toContainText('Changed');
  await expect(team).toContainText('2 versions later');
  await expect(table.getByText('Changed', { exact: true })).toHaveCount(1);
  const model = table.getByRole('row').filter({ hasText: 'Model' });
  await expect(model).toContainText('codex:gpt-6-sol:high');
  await expect(model).toContainText('Not retained');
  await expect(model.getByRole('link')).toHaveCount(0);
  await expect(table.getByRole('row').filter({ hasText: 'Platform' })).toContainText('Not retained');

  const open = team.getByRole('link', { name: 'v7 · 10.12.' });
  expect(await readStudioHint(open)).toBe(decisionVersions[0].then.version);
  await open.click();
  await expect(open).toHaveAttribute('aria-expanded', 'true');
  await expect(section.locator('pre')).toContainText('prs_release');

  for (const [size, width] of [['desktop', 1440], ['phone', 390]] as const) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await section.evaluate(element => element.scrollIntoView({ block: 'start' }));
      await captureDecisionSurface(section, testInfo, `versions-${size}-${theme}.png`);
    }
  }

  await section.getByRole('button', { name: 'Close' }).click();
  await expect(section.locator('pre')).toHaveCount(0);
});

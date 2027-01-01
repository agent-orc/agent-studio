import { expect, test } from '@playwright/test';
import { common } from '../fixtures/decision-desk';
import { captureDecisionSurface, shadowHoldDecision } from '../fixtures/decision-record';
import { setTheme } from '../helpers/theme';

// AGT-4982: a Card steward Shadow hold shows the first verdict, the blind second opinion,
// their comparison and the dispute decider's verdict on its decision detail page.
test('a Shadow hold shows first verdict, second opinion, comparison and adjudication', async ({ context, page }, testInfo) => {
  await common(context);
  const url = '**/api/decision-records/' + shadowHoldDecision.id;
  await page.route(url, route => route.fulfill({ json: shadowHoldDecision }));
  await page.route(url + '/context', route => route.fulfill({ json: { canOverride: false, workspace: 'ws-demo', articles: [] } }));
  await page.route(url + '/cost', route => route.fulfill({ status: 503 }));
  await page.goto(`/#/decisions/${shadowHoldDecision.id}`, { waitUntil: 'domcontentloaded', timeout: 120_000 });

  const section = page.getByTestId('team-decision');
  await expect(section.getByRole('heading', { name: 'Team decision' })).toBeVisible({ timeout: 30_000 });
  await expect(section).toContainText('card.object');
  await expect(section).toContainText('With second opinion');
  await expect(section).toContainText('Shadow, no effect');
  const rows = section.locator('.team-flow > li');
  await expect(rows).toHaveCount(5);
  await expect(rows.nth(0)).toContainText('Second opinion');
  await expect(rows.nth(0)).toContainText('prs_quality_lead');
  await expect(rows.nth(1)).toContainText('First verdict');
  await expect(rows.nth(1)).toContainText('Release');
  await expect(rows.nth(2)).toContainText('Split');
  await expect(rows.nth(3)).toContainText('Dispute decision');
  await expect(rows.nth(3)).toContainText('prs_project_lead');
  await expect(rows.nth(4)).toContainText('Keep holding');
  // The card's effective choice stays the human hold; Shadow steps are advisory.
  await expect(page.locator('.headline-facts').first()).toContainText('Hold for findings');

  for (const [size, width] of [['desktop', 1440], ['phone', 390]] as const) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await section.evaluate(element => element.scrollIntoView({ block: 'start' }));
      await captureDecisionSurface(section, testInfo, `team-flow-${size}-${theme}.png`);
    }
  }
});

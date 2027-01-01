import { expect, test } from '@playwright/test';
import { common } from '../fixtures/decision-desk';
import { captureDecisionSurface, detailedDecision, stubDecisionDetail } from '../fixtures/decision-record';
import { setTheme } from '../helpers/theme';

// AGT-4978: the change record page shows the figures before and after the change and its outcome.
test('a change record shows its effect before and after, the windows and what overlapped', async ({ context, page }, testInfo) => {
  await common(context);
  await stubDecisionDetail(page, true);
  const changedAt = '2026-12-01T10:00:00Z';
  const record = {
    ...detailedDecision,
    question: 'Change team member settings prs_quality',
    options: [{ id: 'apply', label: 'Applied' }],
    choice: 'apply',
    places: { ...detailedDecision.places!, cardKeys: [], documentPaths: [] },
    deciders: [],
    timeline: [{
      atUtc: changedAt, kind: 'change', status: 'decided' as const, choice: 'apply', reasons: 'Cheaper model for routine checks.',
      deciders: [{ kind: 'owner' as const, identity: 'human:owner', verdict: 'apply', atUtc: changedAt, shadow: false }],
    }],
  };
  const figure = (id: string, label: string, unit: string, before: number | null, after: number | null,
    weeks: (number | null)[], variation: number | null, movement: string, basis = 20) => ({
    figure: id, label, unit, lowerIsBetter: id !== 'm1-acceptance', before, beforeBasis: before === null ? 0 : basis,
    after, afterBasis: after === null ? 0 : basis, beforeWeeks: weeks, variation, movement,
  });
  await page.route('**/api/decision-records/' + record.id, route => route.fulfill({ json: record }));
  await page.route('**/api/decision-records/' + record.id + '/effect', route => route.fulfill({ json: {
    decisionId: record.id, changedAtUtc: changedAt,
    area: { level: 'member', objectKind: 'team-member', objectId: 'prs_quality', teamIds: [], teamMemberIds: ['prs_quality'] },
    before: { startUtc: '2026-11-17T10:00:00Z', endUtc: changedAt, runs: 22 },
    after: { startUtc: changedAt, endUtc: '2026-12-15T10:00:00Z', runs: 24 },
    state: 'closed', outcome: 'better',
    reason: 'Better beyond its weekly variation: M4 Cost per run. No figure got worse by that much.',
    figures: [
      figure('m1-acceptance', 'M1 Acceptance rate', '% of resolved decisions', 91.7, 92.3, [90.9, 92.3], 1.4, 'within-variation', 12),
      figure('m2-rounds-per-card', 'M2 Rounds per card', 'runs per card', 1.5, 1.4, [1.6, 1.4], 0.2, 'within-variation', 8),
      figure('m3-overrides', 'M3 Owner overrides', 'per 100 decisions', 8.3, 7.7, [9.1, 7.7], 1.4, 'within-variation', 12),
      figure('m4-cost-per-run', 'M4 Cost per run', 'USD', 1.025, 0.6, [1, 1.05], 0.05, 'better'),
      figure('m5-later-errors', 'M5 Later errors', 'per 100 decisions', null, null, [null, null], null, 'unknown'),
    ],
    overlaps: [
      { kind: 'change', atUtc: '2026-12-04T09:00:00Z', label: 'Change prompt brief-check', decisionId: 'DEC-INST-14', sameArea: false },
      { kind: 'platform', atUtc: '2026-12-08T06:30:00Z', label: 'Platform deploy 9f9f9f9f9f9f to 8d8d8d8d8d8d', decisionId: null, sameArea: false },
    ],
    computedAtUtc: '2026-12-15T11:00:00Z',
  } }));

  await page.goto(`/#/decisions/${record.id}`, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  const section = page.getByTestId('change-effect');
  await expect(section.getByRole('heading', { name: 'Effect', exact: true })).toBeVisible({ timeout: 30_000 });
  await expect(section.getByTestId('change-effect-outcome')).toContainText('Better');
  const table = section.getByRole('table', { name: 'Effect' });
  await expect(table.getByTestId('change-effect-figure')).toHaveCount(5);
  const cost = table.getByTestId('change-effect-figure').filter({ hasText: 'Cost per run' });
  await expect(cost).toContainText('1.025');
  await expect(cost).toContainText('0.6');
  await expect(cost).toContainText('Better');
  await expect(section.getByTestId('change-effect-overlap')).toHaveCount(2);
  await expect(section.getByRole('link', { name: 'Change prompt brief-check' })).toHaveAttribute('href', '#/decisions/DEC-INST-14');

  for (const [size, width] of [['desktop', 1440], ['phone', 390]] as const) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await section.evaluate(element => element.scrollIntoView({ block: 'start' }));
      // On a phone the shell's status bar covers the lower part of a tall section, so the viewport is captured.
      await captureDecisionSurface(size === 'phone' ? page : section, testInfo, `change-effect-${size}-${theme}.png`);
    }
  }
});

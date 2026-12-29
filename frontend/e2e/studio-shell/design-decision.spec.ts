import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import { common, openDesk } from '../fixtures/decision-desk';
import { detailedDecision, stubDecisionDetail } from '../fixtures/decision-record';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';

test('design decision in the desk and record', async ({ context, page }) => {
  await context.route('**/api/**', route => route.fulfill({ json: [] }));
  await stubMockedStudioSession(page);
  await common(context);
  await page.route('**/api/v1/studio/runner/status**', route => route.fulfill({ json: { projects: {} } }));
  await stubDecisionDetail(page, true);
  const design = {
    ...detailedDecision, versions: [], places: { cardKeys: ['AGT-5684'], dossierEntries: [] },
    status: 'open', choice: null, reasons: null, deciders: [],
    question: 'How should visual review concerns on AGT-5684 be resolved?',
    options: ['accept', 'changes-required', 'waive'].map(id => ({ id, label: id })),
    timeline: [{ atUtc: detailedDecision.timeline[0].atUtc, kind: 'design-review-grounds',
      designGrounds: { decisionKind: 'design.review.ui', shadow: false, rules: [{ id: 'DR-23', statement: 'Use the corner scale.' }] } },
      { atUtc: detailedDecision.timeline[1].atUtc, teamDecision: {
        role: 'outcome', flow: 'owner', right: 'owner-only', decisionKind: 'design.review.ui', shadow: false,
      }, choice: null }] };
  await page.route('**/api/decision-records/team-changes', route => route.fulfill({ json: [
    { id: design.id, question: design.question, kind: 'design-review-grounds', pinned: true },
  ] }));
  await page.route('**/api/decision-records/' + design.id, route => route.fulfill({ json: design }));
  const capture = async (view: string) => {
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      for (const value of ['light', 'dark'] as const) {
        await setTheme(page, value);
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
        if (process.env.JOB_RESULTS_DIR) await page.screenshot({ animations: 'disabled', fullPage: true, path: join(
          process.env.JOB_RESULTS_DIR, view, `${process.env['PICTURE_STAGE'] ?? 'after'}-${width}-${value}.png`) });
      }
    }
  };
  await openDesk(page, '/#/decision-desk');
  const link = page.getByRole('link', { name: design.question });
  await expect(link).toBeVisible();
  await expect(page.getByText('Design decision', { exact: true })).toBeVisible();
  await expect(page.getByText('No open decisions.')).toHaveCount(0);
  await capture('desk');
  await link.click();
  await expect(page.getByRole('heading', { name: design.question })).toBeVisible();
  await expect(page.getByLabel('New outcome')).toBeVisible();
  await expect(page.getByLabel('New outcome').locator('option')).toHaveText([
    'Choose an outcome', 'Accept', 'Changes required', 'Waive',
  ]);
  await capture('record');
  await page.getByLabel('New outcome').selectOption('waive');
  await page.getByLabel('Rule to waive').selectOption('DR-23');
  await page.getByLabel('Reason', { exact: true }).fill('The reference allows this exception.');
  await page.route('**/api/decision-records/' + design.id + '/override', async route => {
    expect(route.request().postDataJSON()).toEqual({ expectedSteps: 2, choice: 'waive',
      reason: 'The reference allows this exception.', ruleId: 'DR-23' });
    await route.fulfill({ json: { ...design, choice: 'waive', status: 'overridden' } });
  });
  await page.getByRole('button', { name: 'Save decision' }).click();
  await expect(page.getByText('Decision saved.')).toBeVisible();
});

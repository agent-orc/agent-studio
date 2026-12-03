import { expect, test, type BrowserContext, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';
import { attention, CARD, common, DELIVERY, deliveryDetail, EVIDENCE, NOW, openDesk, PROJECT } from '../fixtures/decision-desk';

test.setTimeout(240_000);

const ACTION = 'accept-and-move-gap';
const OVERRIDE = 'accept-and-move-gap-with-override';
const FINDING = 'The report omits the warm-cache restore measurements.';
const WORK = 'Capture warm-cache restore timings and attach the raw samples.';
const CRITERION = 'Publish 30 samples and report median and p95 restore time in milliseconds.';
const TITLE = 'Measure warm-cache restore time';
const REASON = 'The cold-cache report meets the release deadline and can ship now.';
const TARGET = { key: 'REL-19', title: TITLE, lane: '1-preparation',
  link: { label: 'REL-19', href: '/api/tasks/REL-19?project=' + PROJECT } };
const FINDING_ID = 'desk-gap:warm-cache';
const SHA = 'b'.repeat(40);

async function fixture(context: BrowserContext, state: () => { linked?: boolean; override?: boolean; eligible?: boolean }) {
  await common(context, attention(DELIVERY, 'human-review.ready', 'Validate the release manifest'));
  await context.route('**/api/operator/attention/detail', route => {
    const { linked, override, eligible = true } = state();
    const detail = deliveryDetail(linked ? 'rev-2' : 'rev-1', eligible ? [override ? OVERRIDE : ACTION, 'send-back'] : ['send-back']);
    return route.fulfill({ json: {
      ...detail,
      delivery: { ...detail.delivery, gapTransfer: eligible ? { targets: [TARGET], findings: [{
        id: FINDING_ID, aspect: override ? 'requirement-fit' : 'tests', status: 'concerns', finding: FINDING,
        runAttemptId: 'release-run-7', reviewAttemptId: 'release-review-3', result: SHA, report: EVIDENCE,
        requiresOverride: !!override, targetFixed: !!linked, target: linked ? TARGET : null,
        saved: linked ? { targetTitle: TITLE, work: WORK, criterion: CRITERION, reason: REASON } : null,
      }] } : null },
    } });
  });
}

async function draft(page: Page, existing = false) {
  await page.getByRole('radio', { name: 'Accept and move gap' }).check();
  if (existing) await page.getByLabel('Destination').selectOption(TARGET.key);
  else await page.getByLabel('Follow-up title').fill(TITLE);
  await page.getByLabel('Remaining work').fill(WORK);
  await page.getByLabel('Measurable acceptance criterion').fill(CRITERION);
  await page.getByLabel('Reason for accepting now').fill(REASON);
}

async function preview(page: Page) {
  await page.getByRole('button', { name: 'Review decision' }).click();
  const panel = page.getByTestId('decision-action-preview');
  await expect(panel.getByRole('heading', { name: 'Confirm gap transfer' })).toBeFocused();
  for (const text of [FINDING, WORK, CRITERION, TITLE, REASON, 'release-run-7', 'release-review-3', SHA, 'Preparation', PROJECT]) {
    await expect(panel).toContainText(text);
  }
  return panel;
}

test('one confirmation links the follow-up, and retry after a held decision reuses its key', async ({ context, page }) => {
  let linked = false;
  const submissions: unknown[] = [];
  await fixture(context, () => ({ linked }));
  await context.route(`**/api/operator/attention/${PROJECT}/cards/${CARD}/${ACTION}`, route => {
    const body = route.request().postDataJSON();
    submissions.push(body);
    expect(route.request().headers()['if-match']).toBe(linked ? 'card-rev-2' : 'card-rev-1');
    expect(body).toMatchObject({ reason: REASON, gap: {
      findingId: FINDING_ID, targetKey: linked ? TARGET.key : null,
      targetLane: TARGET.lane, title: TITLE, work: WORK, criterion: CRITERION,
    } });
    const applied = linked;
    linked = true;
    return route.fulfill({ status: applied ? 200 : 409, json: {
      id: (applied ? 'a' : 'b').repeat(64), status: applied ? 'applied' : 'refused',
      actor: 'human:release-owner', recordedAtUtc: NOW, gapFindingId: FINDING_ID,
      gap: { findingId: FINDING_ID, targetKey: TARGET.key, link: TARGET.link, created: true },
      intent: { project: PROJECT, subjectKey: CARD, occurrenceId: DELIVERY, sourceRevision: body.revision, reason: REASON, action: ACTION },
      ...(applied ? { effect: { lane: '6-completed' } } : { failure: { error: 'Verify the published delivery.' } }),
    } });
  });
  await openDesk(page);
  await draft(page);
  await preview(page);
  expect(submissions).toHaveLength(0);
  await page.getByTestId('decision-action-confirm').click();
  const receipt = page.getByTestId('decision-action-receipt');
  await expect(receipt).toContainText('Follow-up created, parent held.');
  await expect(receipt.getByRole('link', { name: 'Follow-up REL-19' })).toHaveAttribute('href', TARGET.link.href);
  await page.getByRole('button', { name: 'Refresh and retry gap transfer' }).click();
  await expect(page.getByText('Follow-up selected · REL-19 · ' + TITLE)).toBeVisible();
  await expect(page.getByLabel('Measurable acceptance criterion')).toHaveValue(CRITERION);
  await preview(page);
  await page.getByTestId('decision-action-confirm').click();
  const applied = receipt.filter({ hasText: 'Applied' });
  await expect(applied).toBeVisible();
  await expect(applied.getByRole('link', { name: 'Follow-up REL-19' })).toBeVisible();
  expect(submissions).toHaveLength(2);
});

test('accepting a requirement-fit gap uses an explicit override and an existing destination', async ({ context, page }) => {
  let eligible = false;
  await fixture(context, () => ({ eligible, override: true }));
  await openDesk(page);
  await expect(page.getByRole('radio', { name: 'Send back for another round' })).toBeVisible();
  await expect(page.getByRole('radio', { name: 'Accept and move gap' })).toHaveCount(0);
  eligible = true;
  await page.getByRole('button', { name: 'Refresh', exact: true }).click();
  await draft(page, true);
  await expect(page.getByRole('button', { name: 'Review decision' })).toBeDisabled();
  await page.getByRole('checkbox', { name: 'Use an operator override for this requirement-fit exception' }).check();
  await expect(await preview(page)).toContainText('Operator override confirmed for requirement-fit');
  const submission = page.waitForRequest(`**/api/operator/attention/${PROJECT}/cards/${CARD}/${OVERRIDE}`);
  await context.route(`**/api/operator/attention/${PROJECT}/cards/${CARD}/${OVERRIDE}`,
    route => route.fulfill({ status: 403, json: { error: 'An Owner must authorize this exception.' } }));
  await page.getByTestId('decision-action-confirm').click();
  expect((await submission).postDataJSON().gap.targetKey).toBe(TARGET.key);
  await expect(page.getByRole('alert')).toContainText('An Owner must authorize this exception.');
});

for (const [layout, width, height] of [['desktop', 1440, 900], ['phone', 390, 844]] as const) {
  test(`gap preview fits the ${layout} in both Studio themes`, async ({ browser, baseURL }) => {
    const context = await browser.newContext({ baseURL, viewport: { width, height } });
    try {
      await fixture(context, () => ({}));
      const page = await context.newPage();
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      await openDesk(page);
      await draft(page);
      const panel = await preview(page);
      const screenshots = process.env.JOB_RESULTS_DIR;
      if (screenshots) mkdirSync(screenshots, { recursive: true });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await panel.evaluate(el => el.scrollIntoView({ block: 'center' }));
        await expect(panel.getByTestId('decision-action-confirm')).toBeInViewport();
        expect(await panel.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
        if (screenshots) await panel.screenshot({ path: join(screenshots, `decision-desk-gap-${layout}-${theme}.png`) });
      }
      expect(errors).toEqual([]);
    } finally {
      await context.close();
    }
  });
}

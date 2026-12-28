import { expect, test } from '@playwright/test';
import { join } from 'node:path';
import type { GroupedJobs, TaskInfo } from '../../src/app/models/task.model';
import { attention, common, deliveryDetail, NOW } from '../fixtures/decision-desk';
import { contrastRatio } from '../helpers/contrast';
import { sampleColours, setThemeThroughControl } from '../helpers/theme';

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce' });

const WATCH_PATH = '/release-control/tasks';
const CASES = [
  ['Owner decision', 'operator-decision', 'Choose the production rollback window', 'The release owner must choose a rollback window.'],
  ['Missing input', 'needs-human-input', 'Confirm the manifest source', 'The release team needs the signed manifest location.'],
  ['Integration', 'integration-recovery-exhausted', 'Publish the compatibility report', 'The integration branch advanced after review.'],
  ['Review infrastructure', 'gate-infrastructure', 'Check the review receipt', 'The remote gate timed out before it produced a receipt.'],
  ['Host environment', 'remote-claim-environment', 'Build the release bundle', 'The runner could not prepare its checkout.'],
  ['Agent blocker', 'agent-blocked', 'Validate the migration script', 'The agent could not find a migration fixture.'],
] as const;

/** AGT-5405: reasons as the server stores them, and the text it adds for the reader. */
const SHA = '52ac0d1' + 'b'.repeat(33);
const STORED: Readonly<Record<string, { stored: string; plain: string }>> = {
  'integration-recovery-exhausted': {
    stored: `[integration-recovery-exhausted] The **integration branch** advanced (${SHA}). [Report](/home/agent/runner-work/release/report.md:12)`,
    plain: 'The integration branch advanced.',
  },
  'agent-blocked': {
    stored: 'The remote agent reported a blocker: h11-codex-delivery-proof',
    plain: 'The agent could not continue: the proof of a delivery with Codex is missing.',
  },
};
const REVIEW_REASON = {
  reason: `**Accepted by review** at commit ${SHA}, see [notes](/home/agent/runner-work/release/notes.md).`,
  plainReason: 'The release notes are signed. The work is not merged yet.',
};

test('one Decisions queue groups waits and applies row actions through confirmation', async ({ context, page }) => {
  await common(context);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error' && /NG[0-9]{4}/.test(message.text())) errors.push(message.text()); });
  const removed = new Set<string>();
  const escalated = CASES.map(([, blockerType, title, reason], index) => {
    const key = 'REL-' + (20 + index);
    return {
      id: key, key, title, projectName: 'release-control', watchPath: WATCH_PATH,
      state: '5e-escalated', enteredLaneAt: NOW, plainReason: STORED[blockerType]?.plain,
      parkedBlocker: { blockerType, reason: STORED[blockerType]?.stored ?? reason, parkedAt: NOW },
      ...(index === 2 ? { integration: { failure: { code: 'gate-environment-failure' } } } : {}),
    };
  });
  const review = { id: 'REL-26', key: 'REL-26', title: 'Verify the signed release notes',
    projectName: 'release-control', watchPath: WATCH_PATH, state: '5-human-review', model: 'gpt-6.2-sol', enteredLaneAt: NOW };
  let boardCard: TaskInfo | undefined;
  await context.route('**/api/v1/studio/board?**', async route => {
    if (!boardCard) {
      const response = await route.fetch();
      const board = await response.json() as GroupedJobs;
      boardCard = board.ready?.[0] ?? board.preparation?.[0] ?? board.backlog?.[0] ?? board.humanReview?.[0];
    }
    const cards = escalated.filter(card => !removed.has(card.id));
    if (boardCard && cards[0]?.id === 'REL-20') {
      cards[0] = { ...cards[0], id: boardCard.id, watchPath: boardCard.watchPath,
        key: boardCard.key ?? boardCard.id, projectName: boardCard.projectName };
    }
    await route.fulfill({ json: { escalated: cards, humanReview: [review] } });
  });
  await context.route('**/api/operator/log?**', route => {
    const after = new URL(route.request().url()).searchParams.get('after');
    return route.fulfill({ json: Number(after) ? { cursor: 1, entries: [] } : { cursor: 1, entries: [
      { cursor: 1, cardKeys: ['REL-18'], auditIds: [], timeUtc: NOW, project: 'release-control', text: 'Approved the release plan.' },
    ] } });
  });
  await context.route('**/api/decision-records/changes', route => route.fulfill({ json: [
    { id: 'CH-REL-1', question: 'Update the release gate', atUtc: NOW, kind: 'change-record' },
  ] }));
  await context.route('**/api/operator/attention', route => route.fulfill({ json: { count: 1, items: [
    { ...attention('release-review', 'human-review.ready', review.title), cardKey: review.key, cards: [review.key], ...REVIEW_REASON },
  ] } }));
  await context.route('**/api/operator/attention/detail', route => route.fulfill({ json: {
    ...deliveryDetail('rev-1', ['accept']), occurrenceId: 'release-review', subjectKey: review.key, title: review.title,
  } }));

  await context.route('**/api/tasks/REL-21/continue/base?**', route =>
    route.fulfill({ json: { base: { ref: 'refs/studio/results/rel-21', sha: 'b'.repeat(40), source: 'latest-result' } } }));
  let writes = 0;
  await context.route('**/tasks/REL-21/continue?**', route => {
    writes++;
    expect(route.request().postDataJSON()).toEqual({ prompt: 'Use the signed manifest from the release share.', mode: 'steer' });
    if (writes === 1) return route.fulfill({ status: 409, json: { error: 'Runner admission changed.' } });
    removed.add('REL-21');
    return route.fulfill({ status: 202, json: { status: 'queued' } });
  });
  await context.route('**/tasks/REL-24/move?**', route => {
    expect(route.request().postDataJSON()).toMatchObject({ targetState: '2-ready', expectedSourceState: '5e-escalated' });
    removed.add('REL-24');
    return route.fulfill({ json: {} });
  });
  let replays = 0;
  await context.route('**/tasks/REL-22/integration/retry?**', route => {
    expect(route.request().method()).toBe('POST');
    replays++;
    // Admission queues a replay. The park can stay visible while the work is in flight.
    return route.fulfill({ status: 202, json: { status: 'queued' } });
  });

  await page.goto('/#/decision-desk');
  async function expectDecisionCounts(total: number, escalated: number, review: number) {
    await expect.poll(() => page.evaluate(() => [
      'studio-nav-count-decisions', 'studio-attention-count', 'studio-view-tab-needs-badge', 'decisions-lane-sum',
    ].map(id => document.querySelector(`[data-testid="${id}"]`)?.textContent?.trim()))).toEqual([
      String(total), String(total), String(total), `Escalated ${escalated} + Human review ${review} = ${total}`,
    ]);
    await expect(page.getByRole('heading', { name: 'Decisions', exact: true, level: 1 })).toHaveCount(1);
  }
  const decisions = page.getByTestId('decisions-area');
  await expect(decisions).toHaveAttribute('data-view', 'needs');
  const escalations = page.getByRole('region', { name: 'Escalated', exact: true });
  const human = page.getByRole('region', { name: 'Human review', exact: true });
  await expect(escalations.getByRole('heading', { level: 3 })).toHaveText(CASES.map(([cause]) => cause + ' · 1'));
  await expect(human.getByTestId('decision-waiting-row')).toHaveCount(1);
  // AGT-5405: the reader sees sentences; the stored text stays behind "Technical details".
  for (const region of [escalations, human]) {
    const text = await region.innerText();
    expect(text).not.toContain('**');
    expect(text).not.toContain('](');
    expect(text).not.toMatch(/(^|[\s(])\/home\//);
    expect(text).not.toMatch(/\b[0-9a-f]{7,}\b/);
  }
  await expect(escalations).toContainText(STORED['agent-blocked'].plain);
  await expect(human).toContainText(REVIEW_REASON.plainReason);
  const details = human.getByRole('button', { name: 'Technical details' });
  await details.click();
  await expect(human.getByTestId('technical-details-body').locator('strong')).toHaveText('Accepted by review');
  await expect(human.getByTestId('technical-details-body')).toContainText(SHA);
  await details.click();
  await human.getByRole('button', { name: 'Review', exact: true }).click();
  await expect(page.getByTestId('decision-question')).toBeFocused();
  await expect(page.getByRole('radio', { name: /Accept as delivered/ })).toBeVisible();
  await expectDecisionCounts(7, 6, 1);
  await expect(page.getByTestId('studio-view-tab-log-badge')).toHaveText('1');
  await expect(page.getByTestId('studio-view-tab-changes-badge')).toHaveText('1');
  await page.getByTestId('studio-view-tab-log').click();
  await expect(page).toHaveURL(/#\/decisions\/log$/);
  await expect(page.getByText('Approved the release plan.')).toBeVisible();
  await page.getByTestId('studio-view-tab-needs').click();
  await expect(page).toHaveURL(/#\/decisions$/);

  const first = escalations.getByTestId('decision-waiting-row').first();
  expect(boardCard).toBeTruthy();
  await first.getByRole('button', { name: 'Open card' }).click();
  await expect(page).toHaveURL(/#\/tasks\//);
  await page.getByTestId('studio-nav-decisions').click();
  await expect(escalations).toBeVisible();

  const results = process.env.JOB_RESULTS_DIR;
  for (const theme of ['light', 'dark'] as const) {
    await setThemeThroughControl(page, theme);
    await page.getByTestId('studio-main').evaluate(node => { node.scrollTop = 0; });
    for (const tab of ['needs', 'log', 'changes']) {
      const { color, bg } = await sampleColours(page, `[data-testid="studio-view-tab-${tab}-badge"] span`);
      expect(contrastRatio(color, bg), theme + ' ' + tab + ' ' + color + ' on ' + bg).toBeGreaterThanOrEqual(4.5);
    }
    expect(await decisions.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    if (results) await page.screenshot({ path: join(results, `decisions-${theme}-1440x900.png`) });
  }

  const missing = escalations.getByTestId('decision-waiting-row').filter({ hasText: 'REL-21' });
  await missing.getByRole('button', { name: 'Continue round…' }).click();
  const dialog = page.getByRole('dialog', { name: 'Continue round' });
  await expect(dialog).toContainText('The release team needs the signed manifest location.');
  await expect(dialog).toContainText('refs/studio/results/rel-21');
  const send = dialog.getByRole('button', { name: 'Send round' });
  await expect(send).toBeDisabled();
  await dialog.getByRole('textbox', { name: 'Round instructions' }).fill('Use the signed manifest from the release share.');
  expect(writes).toBe(0);
  await send.click();
  await expect(dialog.getByRole('alert')).toHaveText('Runner admission changed.');
  await send.click();
  await expect(dialog).toBeHidden();
  await expect(missing).toHaveCount(0);

  const host = escalations.getByTestId('decision-waiting-row').filter({ hasText: 'REL-24' });
  await host.getByRole('button', { name: 'Retry…' }).click();
  const retry = page.getByRole('dialog', { name: 'Retry' });
  await retry.getByRole('button', { name: 'Cancel' }).click();
  await expect(host).toBeVisible();
  await host.getByRole('button', { name: 'Retry…' }).click();
  const drift = await page.evaluateHandle(() => {
    const samples: string[][] = [];
    const read = () => {
      const counts = ['studio-nav-count-decisions', 'studio-attention-count', 'studio-view-tab-needs-badge']
        .map(id => document.querySelector(`[data-testid="${id}"]`)?.textContent?.trim() ?? '');
      counts.push(document.querySelector('[data-testid="decisions-lane-sum"]')?.textContent?.split('=').at(-1)?.trim() ?? '');
      if (new Set(counts).size > 1) samples.push(counts);
    };
    const observer = new MutationObserver(read);
    observer.observe(document.body, { childList: true, subtree: true, characterData: true });
    read();
    return { observer, samples };
  });
  await retry.getByRole('button', { name: 'Confirm retry' }).click();
  await expect(host).toHaveCount(0);
  await expectDecisionCounts(5, 4, 1);
  expect(await drift.evaluate(({ observer, samples }) => {
    observer.disconnect();
    return samples;
  })).toEqual([]);
  await drift.dispose();

  const integration = escalations.getByTestId('decision-waiting-row').filter({ hasText: 'REL-22' });
  await integration.getByRole('button', { name: 'Retry…' }).click();
  await expect(retry).toContainText('Retry integration of the existing delivery.');
  expect(replays).toBe(0);
  await retry.getByRole('button', { name: 'Confirm retry' }).click();
  await expect(retry).toBeHidden();
  expect(replays).toBe(1);
  await expect(integration).toBeVisible();
  expect(errors).toEqual([]);
});

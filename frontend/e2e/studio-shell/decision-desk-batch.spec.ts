import { expect, test, type BrowserContext, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';
import { common, NOW, openDesk, PROJECT, UNAVAILABLE } from '../fixtures/decision-desk';

test.setTimeout(240_000);

// AGT-4309: six routine accepts, one content concern and one missing proof.
const READY = ['REL-1', 'REL-2', 'REL-3', 'REL-4', 'REL-5', 'REL-6'];
const CONCERN = 'REL-7';
const MISSING = 'REL-8';
const ALL = [...READY, CONCERN, MISSING];
const JOB = 'batch-desk-1';
const EDITED = 'Accepted after checking the rollback note by hand.';
const ROUTINE_REASON = 'All acceptance checks pass; accepted as delivered.';

const occurrence = (key: string) => ({
  id: `review-${key}`, type: 'human-review.ready', title: `Deliver ${key}`, project: PROJECT, cardKey: key, cards: [key],
  reason: `Deliver ${key}`, observedAt: NOW, suggestedOperations: [], isDecision: true,
});

function member(key: string) {
  const ready = READY.includes(key);
  const concern = key === CONCERN;
  return {
    jobId: key.toLowerCase(), key, project: PROJECT, watchPath: '/work/release-control', title: `Deliver ${key}`,
    state: '5-human-review', revision: `"rev-${key}"`,
    decisionKind: ready ? 'ready' : concern ? 'review-concerns' : 'no-content-verdict',
    action: 'accept', targetState: '6-completed',
    refusalSubtype: ready ? 'none' : 'content',
    authority: ready ? 'routine' : concern ? 'approval-sheet' : 'refused',
    headline: ready ? 'Ready to accept' : concern ? 'Review raised a concern' : 'Proof is missing',
    proposedReason: ready ? ROUTINE_REASON : concern ? 'The review found an unverified rollback.' : 'The research report is missing.',
    reservation: concern ? 'Rollback step is not verified.' : null, evidence: null, correlation: `review-${key}`,
  };
}

function job(status: 'running' | 'completed', submitted: { jobId: string; reason: string; correlation: string }[]) {
  const results = status === 'running' ? [] : submitted.map((item, index) => {
    const changed = item.jobId === 'rel-5';
    return {
      index, jobId: item.jobId, durationMs: 4, reason: item.reason, correlation: item.correlation,
      status: changed ? 'skipped' : 'moved',
      message: changed ? 'revision-changed: The card changed after the preview; nothing was applied.' : null,
    };
  });
  return {
    id: JOB, status, total: submitted.length, completed: results.length,
    succeeded: results.filter(r => r.status === 'moved').length, skipped: results.filter(r => r.status === 'skipped').length,
    failed: 0, results, message: null, createdAt: NOW, startedAt: NOW, finishedAt: status === 'completed' ? NOW : null,
  };
}

interface Server {
  posts: { idempotencyKey: string; items: { jobId: string; reason: string; correlation: string; expectedRevision: string }[] }[];
  open: string[];
  reads: number;
}

async function mockServer(context: BrowserContext, server: Server, options: { loseFirstResponse?: boolean; stale?: boolean } = {}) {
  await common(context);
  await context.route('**/api/operator/attention', route => route.fulfill({ json: {
    items: server.open.map(occurrence), count: server.open.length, decisionCount: server.open.length,
  } }));
  await context.route('**/api/operator/attention/detail', route => route.fulfill({ json: UNAVAILABLE, status: 404 }));
  await context.route('**/api/tasks/batch-move/preview', route => {
    const items = route.request().postDataJSON().items as { jobId: string; correlation: string }[];
    expect(items.map(item => item.correlation)).toEqual(expect.arrayContaining(server.open.map(key => `review-${key}`)));
    return route.fulfill({ json: { checkedAtUtc: NOW, members: items.map(item => member(item.jobId)) } });
  });
  await context.route('**/api/tasks/batch-move', async route => {
    const body = route.request().postDataJSON();
    server.posts.push(body);
    if (options.stale) {
      return route.fulfill({ status: 409, json: { error: 'batch-members-stale', message: 'stale',
        members: [{ jobId: 'rel-2', error: 'member-revision-mismatch' }] } });
    }
    if (options.loseFirstResponse && server.posts.length === 1) return route.abort('connectionreset');
    return route.fulfill({ status: 202, json: job('running', body.items) });
  });
  await context.route(`**/api/tasks/batch-move/${JOB}`, route => {
    server.reads++;
    const submitted = server.posts.at(-1)!.items;
    if (server.reads < 2) return route.fulfill({ json: job('running', submitted) });
    // The four applied occurrences clear; the skipped, deselected and exception cards stay open.
    server.open = ALL.filter(key => !['REL-1', 'REL-2', 'REL-3', 'REL-4'].includes(key));
    return route.fulfill({ json: job('completed', submitted) });
  });
}

async function previewReadyGroup(page: Page) {
  await page.getByTestId('decision-batch-preview').press('Enter');
  const groups = page.getByTestId('decision-batch-group');
  await expect(groups).toHaveCount(3);
  await expect(groups.first()).toContainText('Ready to accept');
  await expect(groups.first()).toContainText('6');
  await expect(page.getByTestId('decision-batch-member')).toHaveCount(6);
}

test('desk previews a same-kind group, submits five and reconciles every member after a lost response and a reload',
  async ({ page, context }) => {
    const server: Server = { posts: [], open: [...ALL], reads: 0 };
    await mockServer(context, server, { loseFirstResponse: true });
    await openDesk(page);
    await previewReadyGroup(page);

    await page.getByRole('checkbox', { name: 'Include REL-6' }).uncheck();
    await page.getByRole('textbox', { name: 'Reason for REL-1' }).fill(EDITED);
    await expect(page.getByTestId('decision-batch-submit')).toHaveText('Accept 5 selected');
    await page.getByTestId('decision-batch-submit').press('Enter');

    const result = page.getByTestId('decision-batch-result');
    await expect(result).toContainText('Batch finished.', { timeout: 30_000 });
    // The first response was lost; the retry carried the same key and the same members.
    expect(server.posts).toHaveLength(2);
    expect(server.posts[1].idempotencyKey).toBe(server.posts[0].idempotencyKey);
    expect(server.posts[0].items.map(item => item.jobId)).toEqual(['rel-1', 'rel-2', 'rel-3', 'rel-4', 'rel-5']);
    expect(server.posts[0].items[0]).toMatchObject({ reason: EDITED, expectedRevision: '"rev-REL-1"', correlation: 'review-REL-1' });
    expect(server.posts[0].items[1].reason).toBe(ROUTINE_REASON);

    await expectOutcomes(page);
    // Only the four applied occurrences clear from the queue.
    await expect(page.getByTestId('decision-queue-row')).toHaveCount(4);
    for (const key of ['REL-5', 'REL-6', CONCERN, MISSING]) {
      await expect(page.getByTestId('decision-queue-row').filter({ hasText: `Deliver ${key}` })).toHaveCount(1);
    }

    if (process.env.JOB_RESULTS_DIR) await capture(page, process.env.JOB_RESULTS_DIR, 'decision-batch-result');

    // Reopen: the stored job reconnects and reconciles without resubmitting a success.
    await openDesk(page);
    await expectOutcomes(page);
    expect(server.posts).toHaveLength(2);

    await page.getByTestId('decision-batch-dismiss').press('Enter');
    await expect(page.getByTestId('decision-batch-result')).toHaveCount(0);
    expect(await page.evaluate(() => localStorage.getItem('studio.decision-desk.batch.v1'))).toBeNull();
  });

test('exceptions go to the approval sheet, refusals stay out of every batch, stale members apply nothing',
  async ({ page, context }) => {
    const server: Server = { posts: [], open: [...ALL], reads: 0 };
    await mockServer(context, server, { stale: true });
    await openDesk(page);
    await previewReadyGroup(page);

    await page.getByTestId('decision-batch-group').filter({ hasText: 'Review raised a concern' }).press('Enter');
    await expect(page.getByTestId('decision-batch-handoff')).toContainText('up to 25 cards');
    await expect(page.getByTestId('decision-batch-approval-link')).toHaveAttribute('href', '/workspace/settings/access');
    await expect(page.getByRole('checkbox')).toHaveCount(0);
    await expect(page.getByTestId('decision-batch-submit')).toHaveCount(0);
    if (process.env.JOB_RESULTS_DIR) await capture(page, process.env.JOB_RESULTS_DIR, 'decision-batch-handoff');

    await page.getByTestId('decision-batch-group').filter({ hasText: 'Proof is missing' }).press('Enter');
    await expect(page.getByTestId('decision-batch-sheet')).toContainText('The completion checks refuse these cards.');
    await expect(page.getByTestId('decision-batch-submit')).toHaveCount(0);

    await page.getByTestId('decision-batch-group').first().press('Enter');
    await page.getByTestId('decision-batch-submit').press('Enter');
    await expect(page.getByRole('alert')).toContainText('Nothing was applied. Preview the group again.');
    await expect(page.getByTestId('decision-batch-member').filter({ hasText: 'REL-2' })).toHaveClass(/batch-stale/);
    expect(server.posts).toHaveLength(1);
    expect(await page.evaluate(() => localStorage.getItem('studio.decision-desk.batch.v1'))).toBeNull();
    if (process.env.JOB_RESULTS_DIR) await capture(page, process.env.JOB_RESULTS_DIR, 'decision-batch-preview');
  });

async function expectOutcomes(page: Page) {
  const result = page.getByTestId('decision-batch-result');
  await expect(result).toBeVisible({ timeout: 30_000 });
  const totals = page.getByTestId('decision-batch-totals');
  await expect(totals).toContainText('Applied4');
  await expect(totals).toContainText('Skipped1');
  await expect(totals).toContainText('Deselected1');
  const outcomes = page.getByTestId('decision-batch-outcome');
  await expect(outcomes).toHaveCount(6);
  await expect(outcomes.filter({ hasText: 'REL-1' })).toContainText(EDITED);
  await expect(outcomes.filter({ hasText: 'REL-5' })).toHaveAttribute('data-outcome', 'skipped');
  await expect(outcomes.filter({ hasText: 'REL-5' })).toContainText('The card changed after the preview');
  await expect(outcomes.filter({ hasText: 'REL-6' })).toHaveAttribute('data-outcome', 'deselected');
}

async function capture(page: Page, dir: string, name: string) {
  mkdirSync(dir, { recursive: true });
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.getByTestId('decision-batch').evaluate(el => el.scrollIntoView({ block: 'start' }));
      expect(await page.getByTestId('studio-main').evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
      await page.screenshot({ path: join(dir, `${name}-${viewport.width}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}

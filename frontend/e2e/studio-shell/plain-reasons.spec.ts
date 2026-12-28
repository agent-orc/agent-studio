import { expect, test, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import type { GroupedJobs, TaskInfo } from '../../src/app/models/task.model';
import { attention, common, deliveryDetail, PROJECT } from '../fixtures/decision-desk';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5405: Decisions, Overview, Operations and the board show the plain reason
 * of the server. "Technical details" opens the stored text as Markdown.
 * PLAIN_REASON_STAGE=before captures the pages without the checks.
 */
const STAGE = process.env['PLAIN_REASON_STAGE'] ?? 'after';
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', 'test-results'), 'plain-reasons', STAGE);
const WIDTHS = [1280, 1440, 1920];
const SHA = '52ac0d1' + 'b'.repeat(33);
const PARKED_AT = '2026-12-24T10:00:00Z';

const CARDS = [
  {
    key: 'REL-31', blockerType: 'gate-infrastructure', title: 'Move the secrets of the control plane to Vault',
    plain: 'Implemented SM-D6 option H3. The dedicated control-plane stack loads the secret store KEK and GitHub App credentials from Vault, keeps one-shot CLI logins outside the API data volume, and defers legacy code review to remote execution.',
    stored: 'Implemented **SM-D6 option H3**. The dedicated control-plane stack loads the secret store KEK and GitHub App credentials from Vault, keeps one-shot CLI logins outside the API data volume, and defers legacy code review to remote execution. The migration guide covers cutover, rollback and both takeover procedures. [Stage 2 migration guide](/home/agent/runner-work/release/docs/operations/setup/studio-website.md:168)',
  },
  {
    key: 'REL-32', blockerType: 'agent-blocked', title: 'Prove that Codex delivers its work',
    plain: 'The agent could not continue: the proof of a delivery with Codex is missing.',
    stored: 'The remote agent reported a blocker: h11-codex-delivery-proof',
  },
  {
    key: 'REL-33', blockerType: 'environmental', title: 'Show the disk space of every host',
    plain: 'Auto Review had no active owner for 30 minutes. Last run completed at 2026-12-10 08:17 UTC.',
    stored: '[environmental] Auto Review had no active owner for 30 minutes. Last run completed at 2026-12-10 08:17 UTC. Review attempt review_ad5cca8e3178425fb9ba9cabe329d50e is terminal.',
  },
  {
    key: 'REL-34', blockerType: 'integration-recovery-exhausted', title: 'Publish the compatibility report',
    plain: 'The delivery contains commits that do not name this card. The agent has to add the card key to them.',
    stored: `Remote commit attribution rejected for 'REL-34': commits lacking task attribution: 52ac0d1 (Refresh the report), 03dabcf (Fix a typo).`,
  },
];
const REVIEW = {
  key: 'REL-35', title: 'Restore a server in one hour',
  plain: 'A lost server comes back from the nightly copy in less than an hour. A passing test run of the merged code is missing.',
  stored: 'Needs human review. Check acceptance readiness before accepting.',
};

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });

async function mockReasons(context: BrowserContext): Promise<void> {
  await common(context);
  const card = (key: string, title: string, state: string, template: Partial<TaskInfo>) => ({
    ...template, projectName: PROJECT, id: key, key, displayKey: key, taskKey: key, title, summary: null, shortVersion: null, state, enteredLaneAt: PARKED_AT,
  });
  await context.route(/\/api\/(v1\/studio\/board|tasks\/grouped)(\?|$)/, async route => {
    const response = await route.fetch();
    if (!response.ok()) return route.fulfill({ response });
    const board = await response.json() as GroupedJobs;
    const template = Object.values(board).flat()[0] as TaskInfo;
    return route.fulfill({ response, json: {
      ...board,
      escalated: CARDS.map(row => ({ ...card(row.key, row.title, '5e-escalated', template), plainReason: row.plain,
        parkedBlocker: { blockerType: row.blockerType, reason: row.stored.slice(0, 99) + (row.stored.length > 99 ? '…' : ''), parkedAt: PARKED_AT } })),
      humanReview: [{ ...card(REVIEW.key, REVIEW.title, '5-human-review', template), shortVersion: 'A lost server comes back from the nightly copy in less than an hour.' }],
    } });
  });
  await context.route('**/api/operator/attention', async route => {
    const items = [
      ...CARDS.map(row => ({ ...attention('escalation-' + row.key, 'escalation.opened', row.title), project: PROJECT,
        cardKey: row.key, cards: [row.key], reason: row.stored, plainReason: row.plain, observedAt: PARKED_AT })),
      { ...attention('review-' + REVIEW.key, 'human-review.ready', REVIEW.title), project: PROJECT, cardKey: REVIEW.key, cards: [REVIEW.key],
        reason: REVIEW.stored, plainReason: REVIEW.plain, observedAt: PARKED_AT },
    ];
    await route.fulfill({ json: { items, count: items.length } });
  });
  await context.route('**/api/operator/attention/detail', route => {
    const { occurrenceId, subjectKey } = route.request().postDataJSON() as { occurrenceId: string; subjectKey: string };
    const row = CARDS.find(entry => entry.key === subjectKey) ?? REVIEW;
    const detail = deliveryDetail('rev-1', [], SHA);
    return route.fulfill({ json: { ...detail, occurrenceId, subjectKey, title: row.title, whyNow: row.stored, plainReason: row.plain,
      delivery: { ...detail.delivery, stop: { code: 'integration-dead-end', reason: row.stored, plainReason: row.plain } } } });
  });
  await context.route(/\/api\/tasks\/REL-3\d\/details\/overview/, route => {
    const key = /REL-3\d/.exec(route.request().url())![0];
    const row = CARDS.find(entry => entry.key === key)!;
    return route.fulfill({ json: { data: { parkedBlocker: { blockerType: row.blockerType, reason: row.stored, parkedAt: PARKED_AT } } } });
  });
}

/** What a reader must not see before "Technical details" is open. */
async function expectPlain(surface: Locator): Promise<void> {
  const text = await surface.innerText();
  expect(text).not.toContain('**');
  expect(text).not.toContain('](');
  expect(text).not.toMatch(/(^|\s)\/home\//);
  expect(text).not.toMatch(/\b(?=[0-9a-f]*\d)[0-9a-f]{7,}\b/);
}

async function openDetails(page: Page, scope: Locator): Promise<void> {
  const toggle = scope.getByRole('button', { name: 'Technical details' }).first();
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  const body = scope.getByTestId('technical-details-body').first();
  await expect(body.locator('strong')).toHaveText('SM-D6 option H3');
  await expect(body).toContainText('cutover, rollback and both takeover procedures');
  await expect(page.getByRole('dialog')).toHaveCount(0);
}

const PAGES = [
  { name: 'decisions', path: '/#/decisions', surface: 'decisions-area', scope: 'decision-waiting-row' },
  { name: 'overview', path: '/#/overview', surface: 'work-overview-needs', scope: 'work-overview-needs' },
  { name: 'operations', path: '/#/operations', surface: 'run-operations-escalations', scope: 'run-escalation-row' },
  { name: 'board', path: '/#/board', surface: 'studio-main', scope: 'task-card-escalation-reason' },
] as const;

for (const target of PAGES) {
  test(`${target.name} shows plain reasons and keeps the stored text`, async ({ context, page }) => {
    mkdirSync(RESULTS, { recursive: true });
    await mockReasons(context);
    await page.setViewportSize({ width: WIDTHS[0], height: 900 });
    await page.goto(target.path);
    const surface = page.getByTestId(target.surface);
    await expect(surface).toContainText(target.name === 'overview' ? 'REL-31' : 'Auto Review had no active owner', { timeout: 60_000 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      for (const width of WIDTHS) {
        await page.setViewportSize({ width, height: 900 });
        if (target.name === 'board') await page.getByText('REL-31').first().scrollIntoViewIfNeeded();
        // The theme change fades in; a picture in between has pale text.
        await page.evaluate(() => Promise.all(document.getAnimations()
          .filter(animation => Number.isFinite(animation.effect?.getComputedTiming().endTime)).map(animation => animation.finished.catch(() => null))));
        await page.screenshot({ path: join(RESULTS, `${target.name}-${theme}-${width}.png`) });
      }
    }
    if (STAGE === 'before') return;
    await expect(surface).toContainText('Implemented SM-D6 option H3.');
    await expectPlain(surface);
    await openDetails(page, target.name === 'overview' ? surface : target.name === 'board'
      ? page.locator('app-task-card-lane-facts').filter({ hasText: 'SM-D6' })
      : page.getByTestId(target.scope).filter({ hasText: 'SM-D6' }));
    await page.screenshot({ path: join(RESULTS, `${target.name}-details-open.png`) });
  });
}

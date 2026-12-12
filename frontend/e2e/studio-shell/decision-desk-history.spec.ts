import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

const PROJECT = 'release-control';
const ARTICLE = { scope: 'installation', slug: 'review-decisions', revision: 1 };
const ARTICLE_HREF = '#/magazine/installation/review-decisions/1';
const TIME = '2026-11-28T11:00:00Z';
const RECEIPT_ID = 'b'.repeat(64);
const OWNER = 'human:release-owner';
const OPERATOR = 'operator-agent:release/session:review';
const REASON = 'The report still needs the exact release commit and a repeatable manifest check.';
const INSTRUCTION = 'Run the manifest check again and attach the commit SHA.';

const direct = {
  cursor: 1, project: PROJECT, kind: 'decided', actor: OWNER, timeUtc: '2026-11-28T10:00:00Z',
  cardKeys: ['REL-11'], auditIds: ['operator:322'], text: 'Release notes accepted.',
  decision: {
    receiptId: 'a'.repeat(64), attribution: 'direct', subject: 'Review the release notes',
    choice: 'accept', reason: 'The notes match the published release manifest.', lane: '6-completed',
  },
};
const delegated = {
  cursor: 2, project: PROJECT, kind: 'decided', actor: OPERATOR, timeUtc: TIME,
  cardKeys: ['REL-12'], auditIds: ['operator:323'], text: REASON,
  decision: {
    receiptId: RECEIPT_ID, attribution: 'delegated', subject: 'Validate the release manifest',
    choice: 'send-back', reason: REASON, delegatedBy: OWNER, grantId: 'sgr-release-review',
    lane: '2-ready', followUp: 'queued', instruction: INSTRUCTION,
    timeline: '/api/tasks/REL-12/timeline?project=release-control',
  },
};
const legacy = {
  cursor: 3, project: PROJECT, kind: 'decided', actor: 'local-operator', timeUtc: '2026-11-27T18:00:00Z',
  cardKeys: ['REL-07'], auditIds: ['evening-log'], text: 'The operator recorded the review disposition.',
};

async function openHistory(page: Page) {
  await page.goto('/#/decision-desk', { waitUntil: 'domcontentloaded' });
  await expect(page.getByRole('heading', { name: 'Decision Desk' })).toBeVisible();
  await page.getByText('Answered', { exact: true }).click();
}

test('Answered reloads scoped decisions and opens the attached Magazine revision', async ({ context, page }) => {
  let published = false;
  let articleReadable = true;
  const articleRequests: string[] = [];

  await context.route('**/api/operator/attention', route => route.fulfill({ json: { items: [], count: 0 } }));
  await context.route('**/api/operator/log?**', route => {
    const params = new URL(route.request().url()).searchParams;
    expect(params.get('kind')).toBe('decided');
    const after = Number(params.get('after'));
    const rows = [
      { ...direct, article: published ? ARTICLE : null },
      { ...delegated, article: published ? ARTICLE : null },
      legacy,
    ].filter(row => row.cursor > after).slice(0, 2);
    return route.fulfill({ json: { entries: rows, cursor: rows.at(-1)?.cursor ?? after } });
  });
  const author = { principal: OPERATOR, teamMember: null };
  await context.route('**/api/magazine/installation/review-decisions*', route => {
    const revision = new URL(route.request().url()).searchParams.get('revision');
    articleRequests.push(revision ?? '');
    if (!articleReadable) return route.fulfill({ status: 403, json: { error: 'magazine-scope-denied' } });
    return route.fulfill({ json: {
      ...ARTICLE, revision: revision === '1' ? 1 : 2, currentRevision: 2, title: 'Review decisions',
      kind: 'decision-brief', summary: 'The operator’s published account of the review.',
      body: revision === '1' ? 'The original account of these decisions.' : 'The revised account.',
      author, authors: [author], sources: [], pinned: false, updatedAt: TIME,
    } });
  });
  await context.route('**/api/magazine/installation/review-decisions/history', route => route.fulfill({ json: {
    revisions: [{ revision: 2, at: TIME, author, title: 'Review decisions' }, { revision: 1, at: TIME, author, title: 'Review decisions' }],
  } }));

  await openHistory(page);
  const rows = page.getByTestId('decision-journal-entry');
  await expect(rows).toHaveCount(3);
  const operator = rows.filter({ hasText: 'Delegated operator decision' });
  await expect(operator).toContainText(OPERATOR);
  await expect(operator).toContainText(OWNER);
  await expect(operator).toContainText('sgr-release-review');
  await expect(operator).toContainText('Send back for another round');
  await expect(operator).toContainText('Next round queued · Ready');
  await expect(operator).toContainText(REASON);
  await expect(operator).toContainText(INSTRUCTION);
  await expect(operator).toContainText('Publication pending');
  await expect(operator.getByRole('link', { name: 'Follow-up timeline' })).toHaveAttribute('href', delegated.decision.timeline);
  await expect(operator.getByRole('link', { name: 'Reopen receipt' })).toHaveAttribute('href', new RegExp(RECEIPT_ID));

  const human = rows.filter({ hasText: 'Direct human decision' });
  await expect(human).toContainText(OWNER);
  await expect(human).toContainText('Accepted');
  const historic = rows.filter({ hasText: 'Attribution unknown' });
  await expect(historic).toContainText(legacy.text);
  await expect(historic).toContainText('Publication unknown');
  await expect(historic).toContainText('evening-log');

  published = true;
  await page.reload({ waitUntil: 'domcontentloaded' });
  await page.getByText('Answered', { exact: true }).click();
  await expect(rows).toHaveCount(3);
  await expect(human.getByRole('link', { name: /Magazine/ })).toHaveAttribute('href', ARTICLE_HREF);
  const citation = operator.getByRole('link', { name: /Magazine/ });
  await expect(citation).toHaveAttribute('href', ARTICLE_HREF);

  const results = process.env['JOB_RESULTS_DIR'];
  if (results) {
    mkdirSync(results, { recursive: true });
    for (const [device, width, height] of [['desktop', 1440, 900], ['phone', 390, 844]] as const) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        expect(await page.locator('app-decision-desk').evaluate(node => node.scrollWidth)).toBeLessThanOrEqual(width);
        await page.screenshot({ path: join(results, `decision-journal-${device}-${theme}.png`), animations: 'disabled' });
      }
    }
  }

  await citation.click();
  const article = page.getByTestId('magazine-article');
  await expect(article).toContainText('Revision 1 of 2');
  await expect(article).toContainText('The original account of these decisions.');
  expect(articleRequests).toEqual(['1']);

  articleReadable = false;
  await Promise.all([
    page.waitForResponse(response => response.url().includes('review-decisions?revision=1') && response.status() === 403),
    page.reload({ waitUntil: 'domcontentloaded' }),
  ]);
  await expect(page.getByTestId('magazine-unavailable')).toBeVisible();
  await expect(article).toHaveCount(0);
  await expect(page.getByText('The original account of these decisions.')).toHaveCount(0);
  expect(articleRequests).toEqual(['1', '1']);
});

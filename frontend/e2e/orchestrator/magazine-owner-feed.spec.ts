import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { dismissDevErrorDialog, setTheme, type Theme } from '../helpers/theme';

/**
 * ED-11 (AGT-4322): an article revision that asks the owner to act appears
 * as one row in the existing workspace Feed. The row carries the score and
 * the number of owner asks and opens the exact cited revision in the
 * Magazine reader. A cleared request stays as labelled history.
 */
const resultDir = join(process.env.JOB_RESULTS_DIR || 'test-results', 'magazine-owner-feed');
test.setTimeout(120_000);

const project = {
  sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'DEMO',
  workspaceId: 'ws-demo', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z',
};
const workspace = {
  id: 'ws-demo', displayName: 'Demo workspace', sortOrder: 0, isDefault: true,
  color: null, createdAt: '2026-11-10T00:00:00Z', projects: [project],
};
const scope = 'workspace:ws-demo';
const author = { principal: 'agent:research', teamMember: 'Aster', teamMemberId: 'aster', roleId: 'editor' };
const now = Date.now();
const openAt = new Date(now - 5 * 60_000).toISOString();
const clearedAt = new Date(now - 30 * 60_000).toISOString();

const magazineEntries = [
  {
    project: null, watchPath: null, ts: openAt, kind: 'alert', topic: 'magazine-owner-attention',
    summary: 'Owner attention: Security report', reasoning: '2 owner items, score 96 in revision 1.',
    magazine: {
      eventId: `${scope}/security-report@1`, scope, slug: 'security-report', revision: 1, currentRevision: 2,
      title: 'Security report', score: 96, ownerItems: 2, reason: 'first', status: 'open', closedAtRevision: null,
    },
  },
  {
    project: 'Demo Project', watchPath: null, ts: clearedAt, kind: 'observation', topic: 'magazine-owner-attention',
    summary: 'Owner attention (cleared): Quality report',
    reasoning: '1 owner item, score 88 in revision 2. Revision 3 cleared the request.',
    magazine: {
      eventId: 'project:PROJ-002/quality-report@2', scope: 'project:PROJ-002', slug: 'quality-report', revision: 2,
      currentRevision: 3, title: 'Quality report', score: 88, ownerItems: 1, reason: 'first', status: 'cleared',
      closedAtRevision: 3,
    },
  },
];

const ownerItem = (id: string, importance: number, proposal: string) => ({
  id, headline: `Finding ${id}`, importance, howDerived: 'Scored by the security editor.',
  evidence: ['Synthetic evidence'], proposal, needsOwner: true,
});

async function setup(page: Page): Promise<void> {
  await page.route('**/api/v1/workspaces*', route => route.fulfill({ json: [workspace] }));
  await page.route('**/api/v1/projects*', route => route.fulfill({ json: [project] }));
  await page.route('**/api/runner/orchestrator-feed', route => route.fulfill({
    json: { entries: [], ownerEntries: [], magazineEntries },
  }));
  await page.route('**/api/magazine**', route => {
    const url = new URL(route.request().url());
    const parts = url.pathname.split('/');
    const slug = parts[4] ? decodeURIComponent(parts[4]) : '';
    const article = {
      scope, slug, title: 'Security report', summary: 'Access review findings.', kind: 'report',
      authors: [author], author, sources: [{ kind: 'card', ref: 'AGT-4279' }], createdAt: openAt, updatedAt: openAt,
      revisionAt: openAt, pinned: false, archivedAt: null, bodyBytes: 40, currentRevision: 2,
    };
    if (parts.length === 3) return route.fulfill({ json: { scope, articles: [{ ...article, revision: 2, leadImportance: 96 }] } });
    if (parts[5] === 'history') {
      return route.fulfill({ json: { scope, slug, currentRevision: 2, revisions: [2, 1].map(revision => ({
        revision, at: openAt, author, title: article.title, summary: article.summary, kind: 'report', bodyBytes: 40,
      })) } });
    }
    const revision = Number(url.searchParams.get('revision')) || 2;
    return route.fulfill({ json: {
      ...article, revision, leadImportance: 96, bodyFormat: 'markdown', body: '## Review scope\n\nWorker access.',
      items: [ownerItem('rotate-keys', 96, 'Rotate the deploy keys.'), ownerItem('approve-budget', 88, 'Approve the scanner budget.')],
    } });
  });
}

test('an owner-attention article shows one Feed row that opens the cited revision in both themes', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/feed', { waitUntil: 'domcontentloaded', timeout: 45_000 });
  await dismissDevErrorDialog(page);

  const rows = page.getByTestId('orchestrator-feed-entry').filter({ has: page.getByTestId('orchestrator-entry-magazine') });
  await expect(rows).toHaveCount(2, { timeout: 30_000 });
  const open = rows.filter({ hasText: 'Owner attention: Security report' });
  await expect(open).toHaveCount(1);
  await expect(open).toHaveAttribute('data-entry-kind', 'alert');
  await expect(open.getByTestId('orchestrator-entry-owner-items')).toHaveText('2 asks · 96');
  const link = open.getByTestId('orchestrator-entry-magazine');
  await expect(link).toHaveText('Revision 1');
  await expect(link).toHaveAttribute('href', /\/magazine\/workspace%3Aws-demo\/security-report\/1$/);

  const cleared = rows.filter({ hasText: 'Owner attention (cleared): Quality report' });
  await expect(cleared).toHaveAttribute('data-entry-kind', 'observation');
  await expect(cleared.getByTestId('orchestrator-entry-owner-items')).toHaveText('1 ask · 88');

  // The Alerts filter keeps only the actionable request.
  await page.getByTestId('feed-kind-alert').click();
  await expect(rows).toHaveCount(1);
  await page.getByTestId('feed-kind-all').click();

  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await open.click();
    await page.screenshot({ path: join(resultDir, `feed-owner-attention-${theme}.png`) });
  }

  await page.setViewportSize({ width: 390, height: 844 });
  await expect(open.getByTestId('orchestrator-entry-magazine')).toBeVisible();
  await page.screenshot({ path: join(resultDir, 'feed-owner-attention-390px.png'), fullPage: true });
  await page.setViewportSize({ width: 1440, height: 900 });

  await open.getByTestId('orchestrator-entry-magazine').click();
  await expect(page).toHaveURL(/#\/magazine\/workspace%3Aws-demo\/security-report\/1/);
  const article = page.getByTestId('magazine-article');
  await expect(article).toContainText('Security report', { timeout: 30_000 });
  await expect(article).toContainText('Revision 1 of 2');
  await expect(page.getByText('Earlier revision, read only.')).toBeVisible();
  await setTheme(page, 'light');
  await page.screenshot({ path: join(resultDir, 'cited-revision-light.png') });
  await setTheme(page, 'dark');
  await page.screenshot({ path: join(resultDir, 'cited-revision-dark.png') });
});

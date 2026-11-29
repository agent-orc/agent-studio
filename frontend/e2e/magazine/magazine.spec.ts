import { expect, test, type Locator, type Page } from '@playwright/test';
import { join } from 'node:path';
import { mkdirSync } from 'node:fs';
import { setTheme } from '../helpers/theme';

const resultDir = process.env.JOB_RESULTS_DIR || 'test-results/magazine';
test.setTimeout(120_000);
test.use({ viewport: { width: 1280, height: 900 } });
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
const author = { principal: 'agent:orchestrator', persona: 'Aster', personaId: 'aster', roleId: 'editor' };
const oldAuthor = { principal: 'agent:orchestrator', persona: 'Orchestrator', personaId: null, roleId: null };
const updatedAt = new Date(Date.now() - 3 * 60_000).toISOString();
const visibleCard = {
  id: 'AGT-3715', key: 'AGT-3715', taskKey: '/tmp/demo-project::AGT-3715',
  title: 'Visible magazine card', state: '2-ready', order: 0, agent: 'codex', createdAt: updatedAt,
  watchPath: '/tmp/demo-project', projectName: 'Demo Project', folderPath: '/tmp/demo-project/2-ready/AGT-3715',
  lastActivity: updatedAt, sessionName: null, model: null, cliType: 'codex', useOwnSession: null,
  lastUsage: null, execution: null, commit: null,
};
const baseArticle = (scope: string, slug: string, revision: number) => ({
  scope, slug, revision, title: slug === 'decisions' ? '29 cards wait for you' : 'Project pulse',
  summary: 'A short account of what needs attention today.', kind: 'digest',
  authors: [author, oldAuthor], sources: [{ kind: 'card', ref: 'AGT-3715' }],
  createdAt: updatedAt, updatedAt, pinned: slug === 'decisions', archivedAt: null, bodyBytes: 100,
});

const securitySlug = 'security-report';
const legacySlug = 'legacy-notes';
const zeroSlug = 'routine-report';
const releaseFinding = {
  id: 'release-review', headline: 'Release review misses a required approval', importance: 93,
  howDerived: 'The release checklist held two approvals but required three.',
  evidence: ['AGT-3715', 'UNKNOWN-999', 'docs/release-checklist.md:14'],
  proposal: 'Record the missing approval before releasing.', needsOwner: true,
};
const leadFinding = {
  id: 'worker-access', headline: 'Workers share access to the release queue', importance: 96,
  howDerived: 'The access review confirmed that both worker roles can change the release queue.',
  evidence: ['Worker access review, 27 November'],
  proposal: 'Give each worker role its own queue permissions.', needsOwner: false,
};
const routineFinding = {
  id: 'routine-check', headline: 'Routine check completed', importance: 0,
  howDerived: 'The check found no outstanding action.', evidence: [],
  proposal: 'Continue the scheduled checks.', needsOwner: false,
};
const editorialItems = (slug: string, revision: number) => slug === securitySlug
  ? revision === 1
    ? [{ ...leadFinding, importance: 87 }, { ...releaseFinding, importance: 72 }]
    : [leadFinding, releaseFinding]
  : slug === zeroSlug ? [routineFinding] : [];

function articleSummary(scope: string, slug: string, revision: number) {
  const summary = baseArticle(scope, slug, revision);
  switch (slug) {
    case securitySlug:
      return { ...summary, title: 'Security report', kind: 'report', leadImportance: revision === 1 ? 87 : 96,
        summary: 'Access review findings and the release decisions they support.',
        updatedAt: new Date(Date.parse(updatedAt) - 60 * 60_000).toISOString() };
    case legacySlug:
      return { ...summary, title: 'Legacy notes', kind: 'note' };
    case zeroSlug:
      return { ...summary, title: 'Routine report', kind: 'report', pinned: true, leadImportance: 0,
        updatedAt: new Date(Date.parse(updatedAt) - 120 * 60_000).toISOString() };
    default:
      return { ...summary, leadImportance: null };
  }
}

async function setup(page: Page, initialRevision = 1): Promise<{ revise: () => void }> {
  let revision = initialRevision;
  await page.route('**/api/v1/workspaces*', route => route.fulfill({ json: [workspace] }));
  await page.route('**/api/v1/projects*', route => route.fulfill({ json: [project] }));
  await page.route('**/api/v1/studio/board*', route => route.fulfill({ json: {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [visibleCard], progress: [], failedPickup: [],
    codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
    gitStateAt: null, stale: false,
  } }));
  await page.route('**/api/magazine**', route => {
    const url = new URL(route.request().url());
    const parts = url.pathname.split('/');
    const scope = parts[3] ? decodeURIComponent(parts[3]) : url.searchParams.get('scope') || 'installation';
    const slug = parts[4] || 'decisions';
    const currentRevision = slug === zeroSlug || slug === legacySlug ? 1 : revision;
    if (parts.length === 3) {
      const articles = scope === `workspace:${workspace.id}`
        ? [articleSummary(scope, securitySlug, revision), articleSummary(scope, legacySlug, 1), articleSummary(scope, zeroSlug, 1)]
        : [articleSummary(scope, scope === 'installation' ? 'decisions' : 'pulse', revision)];
      return route.fulfill({ json: { scope, articles } });
    }
    if (parts[5] === 'history') return route.fulfill({ json: { scope, slug, currentRevision, revisions: Array.from({ length: currentRevision }, (_, index) => ({
      revision: currentRevision - index, at: updatedAt, author: index ? oldAuthor : author, title: articleSummary(scope, slug, revision).title,
    })) } });
    const shown = Number(url.searchParams.get('revision')) || currentRevision;
    return route.fulfill({ json: { ...articleSummary(scope, slug, shown), currentRevision, author: shown === 1 ? oldAuthor : author,
      ...(slug === legacySlug ? {} : { items: editorialItems(slug, shown) }),
      body: slug === securitySlug
        ? '## Review scope\n\nThe review covered worker access and release approvals for the November reporting window.'
        : '## Today\n\nAGT-3715, QS-144 and UNKNOWN-999 are mentioned. Demo Project is underway.\n\n<script>alert(1)</script>\n\nThe decision lives in docs/operations/decision-cards/.',
    } });
  });
  await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 45_000 });
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  return { revise: () => { revision = 2; } };
}

async function openInstallation(page: Page): Promise<void> {
  const magazine = page.getByTestId('studio-titlebar-magazine');
  if (await magazine.isVisible()) await magazine.press('Enter');
  else {
    await page.getByTestId('cockpit-header-more').click();
    await page.getByRole('menuitem', { name: 'Magazine', exact: true }).click();
  }
  await expect(page.getByRole('heading', { name: 'Installation magazine' })).toBeVisible();
}

async function openWorkspace(page: Page): Promise<void> {
  await openInstallation(page);
  await page.getByTestId('magazine-view').getByRole('button', { name: workspace.displayName }).click();
  await expect(page.getByRole('heading', { name: 'Demo workspace magazine' })).toBeVisible();
}

test('installation, workspace and project magazines expose their articles and revisions', async ({ page }) => {
  const fixture = await setup(page);
  await openInstallation(page);
  await expect(page.getByTestId('magazine-entry-decisions')).toContainText('Aster · Editor');
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo workspace' }).click();
  await expect(page.getByRole('heading', { name: 'Demo workspace magazine' })).toBeVisible();
  await expect(page.getByTestId(`magazine-entry-${securitySlug}`)).toBeVisible();
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo Project' }).click();
  await expect(page.getByRole('heading', { name: 'Demo Project magazine' })).toBeVisible();
  await page.getByTestId('magazine-entry-pulse').click();
  await expect(page.getByTestId('magazine-body')).toContainText('AGT-3715');
  await expect(page.getByTestId('magazine-body').locator('[data-task-ref="true"]')).toContainText('AGT-3715');
  await expect(page.getByTestId('magazine-body')).toContainText('UNKNOWN-999');
  await expect(page.getByTestId('magazine-body').locator('a', { hasText: 'UNKNOWN-999' })).toHaveCount(0);
  await expect(page.getByTestId('magazine-body').locator('a', { hasText: 'QS-144' })).toHaveCount(0);
  await expect(page.getByTestId('magazine-body')).not.toContainText('Hidden security card');
  await expect(page.getByTestId('magazine-body').locator('script')).toHaveCount(0);
  await expect(page.getByTestId('magazine-history')).toContainText('Revision 1');
  await page.getByTestId('magazine-view').getByRole('button', { name: /Demo Project magazine/ }).click();
  fixture.revise();
  await openInstallation(page);
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo workspace' }).click();
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo Project' }).click();
  await expect(page.getByTestId('magazine-entry-pulse')).toContainText('Updated');
  await page.getByTestId('magazine-entry-pulse').click();
  await expect(page.getByTestId('magazine-history')).toContainText('Revision 1');
  await page.getByRole('button', { name: 'Revision 1' }).click();
  await expect(page.getByText('Earlier revision, read only.')).toBeVisible();
});

test('lead importance distinguishes zero and legacy articles and follows the open revision', async ({ page }) => {
  const fixture = await setup(page);
  await openWorkspace(page);
  const magazine = page.getByTestId('magazine-view');
  const list = magazine.getByTestId('magazine-list');
  const security = list.getByTestId(`magazine-entry-${securitySlug}`);
  const zero = list.getByTestId(`magazine-entry-${zeroSlug}`);
  const legacy = list.getByTestId(`magazine-entry-${legacySlug}`);
  const article = magazine.getByTestId('magazine-article');
  const score = 'magazine-lead-importance';
  const findings = article.getByRole('region', { name: 'Findings' });
  const back = magazine.getByRole('button', { name: /Demo workspace magazine/ });

  await expect(list.getByRole('button').getByTestId(score)).toHaveText([
    '0', 'Unscored', '87',
  ]);
  await expect(zero).toContainText('Pinned');
  await expect(security).toContainText('New');
  await security.click();
  await expect(article.getByTestId(score)).toHaveText('87');
  await back.click();
  await expect(security).not.toContainText('New');

  await legacy.click();
  await expect(article.getByTestId(score)).toContainText('Unscored');
  await expect(findings).toHaveCount(0);
  await back.click();
  await zero.click();
  await expect(article.getByTestId(score)).toHaveText('0');
  await expect(findings).toContainText(routineFinding.headline);
  await expect(findings).toContainText('None cited.');
  await back.click();

  fixture.revise();
  await openWorkspace(page);
  await expect(security).toContainText('Updated');
  await security.click();
  await expect(article.getByTestId(score)).toHaveText('96');
  await expect(article).toContainText('Aster · Editor');
  await expect(article.getByRole('region', { name: 'Article sources' }).getByRole('button', { name: 'AGT-3715' })).toBeVisible();
  await expect(article.getByTestId('magazine-body').getByRole('heading', { name: 'Review scope' })).toBeVisible();

  const revisions = article.getByTestId('magazine-history');
  await revisions.getByRole('button', { name: 'Revision 1' }).click();
  await expect(revisions.getByRole('button', { name: 'Revision 1' })).toHaveAttribute('aria-current', 'true');
  await expect(article.getByTestId(score)).toHaveText('87');
  await expect(findings.getByRole('listitem').filter({ has: page.getByRole('heading', { name: releaseFinding.headline }) })).toContainText('72');
  await expect(article.getByText('Earlier revision, read only.')).toBeVisible();
  await article.getByRole('button', { name: 'Read latest' }).click();
  await expect(article.getByTestId(score)).toHaveText('96');
  await expect(revisions.getByRole('button', { name: 'Revision 2' })).toHaveAttribute('aria-current', 'true');
});

for (const width of [1280, 390]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`scored workspace magazine at ${width}px in ${theme}`, async ({ page }) => {
      mkdirSync(resultDir, { recursive: true });
      const pageErrors: string[] = [];
      page.on('pageerror', error => pageErrors.push(error.message));
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      await setup(page, 2);
      await setTheme(page, theme);
      await openWorkspace(page);
      const magazine = page.getByTestId('magazine-view');
      const security = magazine.getByTestId(`magazine-entry-${securitySlug}`);
      await expect(security.getByTestId('magazine-lead-importance')).toHaveText('96');
      await expect(magazine.getByText('Scores range from 0 to 100.', { exact: false })).toBeVisible();
      await expectNoOverflow(magazine);
      await page.screenshot({ path: join(resultDir, `magazine-list-${width}-${theme}.png`) });
      if (width === 390) {
        await security.scrollIntoViewIfNeeded();
        await page.screenshot({ path: join(resultDir, `magazine-list-scores-${width}-${theme}.png`) });
      }

      await security.click();
      const article = magazine.getByTestId('magazine-article');
      const findings = article.getByRole('region', { name: 'Findings' });
      const title = article.getByRole('heading', { name: 'Security report' });
      await expect(title).toBeFocused();
      await expect(title).toBeInViewport();
      await expect(article.getByTestId('magazine-lead-importance')).toHaveText('96');
      await expect(findings.getByText('Importance ranges from 0 to 100.', { exact: false })).toBeVisible();
      await expect(findings.getByRole('heading', { level: 3 })).toHaveText([leadFinding.headline, releaseFinding.headline]);
      const finding = findings.getByRole('listitem').filter({ has: page.getByRole('heading', { name: releaseFinding.headline }) });
      for (const text of ['93', releaseFinding.howDerived, releaseFinding.proposal, 'Owner needed', ...releaseFinding.evidence]) {
        await expect(finding).toContainText(text);
      }
      await expect(findings.getByText('Owner not needed')).toBeVisible();
      await expect(finding.getByRole('button')).toHaveCount(1);
      await expectNoOverflow(magazine);
      await page.screenshot({ path: join(resultDir, `magazine-article-${width}-${theme}.png`) });

      const citation = finding.getByRole('button', { name: 'AGT-3715', exact: true });
      await page.keyboard.press('Tab');
      await expect(citation).toBeFocused();
      await finding.evaluate(element => element.scrollIntoView({ block: 'center' }));
      await page.screenshot({ path: join(resultDir, `magazine-evidence-${width}-${theme}.png`) });
      await page.keyboard.press('Enter');
      await expect(page.getByTestId(`studio-tab-task:${visibleCard.taskKey}`).getByRole('tab')).toHaveAttribute('aria-selected', 'true');
      expect(pageErrors).toEqual([]);
    });
  }
}

async function expectNoOverflow(magazine: Locator): Promise<void> {
  const sizes = await magazine.evaluate(({ scrollWidth, clientWidth }) => ({ scrollWidth, clientWidth }));
  expect(sizes.scrollWidth).toBeLessThanOrEqual(sizes.clientWidth);
}

import { expect, test, type Locator, type Page } from '@playwright/test';
import { join } from 'node:path';
import { mkdirSync } from 'node:fs';
import { setTheme } from '../helpers/theme';
import { captureDecisionSurface, releaseDecision } from '../fixtures/decision-record';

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
const author = { principal: 'agent:orchestrator', teamMember: 'Aster', teamMemberId: 'aster', roleId: 'editor' };
const oldAuthor = { principal: 'agent:orchestrator', teamMember: 'Orchestrator', teamMemberId: null, roleId: null };
const updatedAt = new Date(Date.now() - 3 * 60_000).toISOString();
const workspaceMagazine = '#/magazine/workspace%3Aws-demo';
const projectMagazine = '#/magazine/project%3APROJ-002';
const projectHubMagazine = '#/projects/PROJ-002/magazine';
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

interface ReaderFixture {
  user: string;
  state: Map<string, number>;
  failNext?: boolean;
}

async function setup(page: Page, edition = { revision: 1 }, path = '/',
  reader: ReaderFixture = { user: 'local', state: new Map() }): Promise<{ revise: () => void }> {
  if (reader.user !== 'local') {
    await page.route('**/api/auth/status', route => route.fulfill({ json: {
      profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: reader.user, username: reader.user, displayName: reader.user, role: 'owner', projects: [] },
    } }));
    await page.route('**/api/auth/iam/operator-agents', route => route.fulfill({ json: [] }));
    await page.route('**/api/auth/sessions', route => route.fulfill({ json: [] }));
  }
  await page.route('**/api/v1/workspaces*', route => route.fulfill({ json: [workspace] }));
  await page.route('**/api/v1/projects*', route => route.fulfill({ json: [project] }));
  await page.route('**/api/v1/studio/board*', route => route.fulfill({ json: {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [visibleCard], progress: [], failedPickup: [],
    codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
    gitStateAt: null, stale: false,
  } }));
  await page.route('**/api/workspaces/ws-demo/team-members/issues', route => {
    const issue = {
      id: 'weekly-2026-11-23', kind: 'weekly', workspaceId: workspace.id, masthead: 'Studio weekly',
      periodStart: '2026-11-23', periodEnd: '2026-11-29', coverageLine: 'Weekly coverage', strapTotal: 0,
      sideStories: [], decisionsNeeded: [], operationsWatch: [], sections: [], trends: [], corrections: [],
      colophon: [], monthlyReview: [], articles: [{
        scope: `workspace:${workspace.id}`, slug: securitySlug, revision: 1, title: 'Security report',
        teamMember: 'Aster', role: 'Editor', summary: 'Access review findings.',
      }],
    };
    return route.fulfill({ json: [{ ...issue, id: 'weekly-2026-11-30', articles: [] }, issue] });
  });
  await page.route('**/api/workspaces/ws-demo/team-members/decks', route => route.fulfill({ json: [] }));
  await page.route('**/api/magazine**', route => {
    const { revision } = edition;
    const url = new URL(route.request().url());
    const parts = url.pathname.split('/');
    if (parts[3] === 'owner-notifications') return route.fulfill({ json: { notices: [] } });
    const scope = parts[3] ? decodeURIComponent(parts[3]) : url.searchParams.get('scope') || 'installation';
    const slug = parts[4] ? decodeURIComponent(parts[4]) : 'decisions';
    if (scope === 'project:private') return route.fulfill({ status: 403, json: { message: 'Private title and body' } });
    const currentRevision = slug === zeroSlug || slug === legacySlug ? 1 : revision;
    const key = (articleSlug: string) => `${reader.user}/${scope}/${articleSlug}`;
    if (parts[5] === 'read-state' && route.request().method() === 'POST') {
      if (reader.failNext) {
        reader.failNext = false;
        return route.fulfill({ status: 503, json: { error: 'magazine-read-state-unavailable' } });
      }
      const { revision: opened } = route.request().postDataJSON() as { revision: number };
      const seen = Math.max(reader.state.get(key(slug)) ?? 0, opened);
      reader.state.set(key(slug), seen);
      return route.fulfill({ json: { revision: seen } });
    }
    if (parts.length === 3) {
      const articles = scope === `workspace:${workspace.id}`
        ? [articleSummary(scope, securitySlug, revision), articleSummary(scope, legacySlug, 1), articleSummary(scope, zeroSlug, 1)]
        : [articleSummary(scope, scope === 'installation' ? 'decisions' : 'pulse', revision)];
      const readState = Object.fromEntries(articles.flatMap(article => {
        const seen = reader.state.get(key(article.slug));
        return seen === undefined ? [] : [[article.slug, seen]];
      }));
      return route.fulfill({ json: { scope, articles, ...(url.searchParams.has('includeReadState') ? { readState } : {}) } });
    }
    if (parts[5] === 'history') return route.fulfill({ json: { scope, slug, currentRevision, revisions: Array.from({ length: currentRevision }, (_, index) => ({
      revision: currentRevision - index, at: updatedAt, author: index ? oldAuthor : author, title: articleSummary(scope, slug, revision).title,
    })) } });
    const shown = Number(url.searchParams.get('revision')) || currentRevision;
    if (shown > currentRevision) return route.fulfill({ status: 404, json: { message: 'Unpublished title and body' } });
    return route.fulfill({ json: { ...articleSummary(scope, slug, shown), currentRevision, author: shown === 1 ? oldAuthor : author,
      ...(slug === securitySlug ? { sources: [{ kind: 'card', ref: shown === 1 ? 'AGT-2715' : 'AGT-3715' }] } : {}),
      ...(slug === 'release-decision' ? { sources: [{ kind: 'decision', ref: releaseDecision.id }] } : {}),
      ...(slug === legacySlug ? {} : { items: editorialItems(slug, shown) }),
      body: slug === securitySlug
        ? '## Review scope\n\nThe review covered worker access and release approvals for the November reporting window.'
        : '## Today\n\nAGT-3715, QS-144 and UNKNOWN-999 are mentioned. Demo Project is underway.\n\n<script>alert(1)</script>\n\nThe decision lives in docs/operations/decision-cards/.',
    } });
  });
  await page.goto(path, { waitUntil: 'domcontentloaded', timeout: 45_000 });
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  return { revise: () => { edition.revision = 2; } };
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
  await page.getByTestId('magazine-entry-decisions').click();
  await expect(page).toHaveURL(/#\/magazine\/installation\/decisions$/);
  await page.reload();
  await expect(page.getByTestId('magazine-article')).toContainText('Revision 1 of 1');
  await page.goBack();
  await expect(page.getByTestId('magazine-entry-decisions')).toBeVisible();
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo workspace' }).click();
  await expect(page.getByRole('heading', { name: 'Demo workspace magazine' })).toBeVisible();
  await expect(page.getByTestId(`magazine-entry-${securitySlug}`)).toBeVisible();
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo Project' }).click();
  await expect(page.getByRole('heading', { name: 'Demo Project magazine' })).toBeVisible();
  await expect(page).toHaveURL(url => url.hash === projectHubMagazine);
  await page.getByTestId('magazine-entry-pulse').click();
  await expect(page).toHaveURL(url => url.hash === `${projectMagazine}/pulse?from=project-hub`);
  await page.reload();
  await expect(page.getByTestId('magazine-body')).toContainText('AGT-3715');
  await expect(page.getByTestId('magazine-body').locator('[data-task-ref="true"]')).toContainText('AGT-3715');
  await expect(page.getByTestId('magazine-body')).toContainText('UNKNOWN-999');
  await expect(page.getByTestId('magazine-body').locator('a', { hasText: 'UNKNOWN-999' })).toHaveCount(0);
  await expect(page.getByTestId('magazine-body').locator('a', { hasText: 'QS-144' })).toHaveCount(0);
  await expect(page.getByTestId('magazine-body')).not.toContainText('Hidden security card');
  await expect(page.getByTestId('magazine-body').locator('script')).toHaveCount(0);
  await expect(page.getByTestId('magazine-history')).toContainText('Revision 1');
  await page.goBack();
  await expect(page).toHaveURL(url => url.hash === projectHubMagazine);
  await expect(page.getByTestId('magazine-entry-pulse')).toBeVisible();
  fixture.revise();
  await openInstallation(page);
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo workspace' }).click();
  await page.getByTestId('magazine-view').getByRole('button', { name: 'Demo Project' }).click();
  await expect(page.getByTestId('magazine-entry-pulse')).toContainText('Updated');
  await page.getByTestId('magazine-entry-pulse').click();
  await expect(page.getByTestId('magazine-history')).toContainText('Revision 1');
  await page.getByRole('link', { name: 'Revision 1' }).click();
  await expect(page.getByText('Earlier revision, read only.')).toBeVisible();
  await page.reload();
  await expect(page.getByTestId('magazine-article')).toContainText('Revision 1 of 2');
  const back = page.getByRole('link', { name: '← Demo Project magazine' });
  await back.click();
  await expect(page).toHaveURL(url => url.hash === projectHubMagazine);
  await expect(page.getByTestId('project-shell').getByTestId('magazine-entry-pulse')).toBeVisible();
  await page.goBack();
  await expect(page.getByTestId('magazine-article')).toContainText('Revision 1 of 2');
  await expect(back).toHaveAttribute('href', projectHubMagazine);
  await page.getByRole('link', { name: 'Read latest' }).click();
  await expect(page.getByTestId('magazine-article')).toContainText('Revision 2 of 2');
  await expect(back).toHaveAttribute('href', projectHubMagazine);
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.getByRole('button', { name: 'Copy revision link' }).click();
  await expect(page.getByText('Revision link copied')).toBeVisible();
  const copied = await page.evaluate(() => navigator.clipboard.readText());
  expect(new URL(copied).hash).toBe(`${projectMagazine}/pulse/2`);
  await page.goto(copied);
  await expect(page).toHaveURL(copied);
  await expect(back).toHaveAttribute('href', projectMagazine);
  await back.click();
  await expect(page).toHaveURL(url => url.hash === projectMagazine);
  await expect(page.getByTestId('magazine-entry-pulse')).toBeVisible();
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
  const back = magazine.getByRole('link', { name: /Demo workspace magazine/ });

  await expect(list.getByRole('link').getByTestId(score)).toHaveText([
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
  await revisions.getByRole('link', { name: 'Revision 1' }).click();
  await expect(revisions.getByRole('link', { name: 'Revision 1' })).toHaveAttribute('aria-current', 'true');
  await expect(article.getByTestId(score)).toHaveText('87');
  await expect(findings.getByRole('listitem').filter({ has: page.getByRole('heading', { name: releaseFinding.headline }) })).toContainText('72');
  await expect(article.getByText('Earlier revision, read only.')).toBeVisible();
  await article.getByRole('link', { name: 'Read latest' }).click();
  await expect(article.getByTestId(score)).toHaveText('96');
  await expect(revisions.getByRole('link', { name: 'Revision 2' })).toHaveAttribute('aria-current', 'true');
});

test('a copied workspace revision opens in a fresh session after the head advances', async ({ page, browser }) => {
  const edition = { revision: 1 };
  const fixture = await setup(page, edition);
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await openWorkspace(page);
  await page.getByTestId(`magazine-entry-${securitySlug}`).click();
  await expect(page).toHaveURL(url => url.hash === `${workspaceMagazine}/${securitySlug}`);
  await page.getByRole('button', { name: 'Copy revision link' }).click();
  await expect(page.getByText('Revision link copied')).toBeVisible();
  const copied = await page.evaluate(() => navigator.clipboard.readText());
  expect(new URL(copied).hash).toBe(`${workspaceMagazine}/${securitySlug}/1`);
  fixture.revise();

  const fresh = await browser.newContext({ serviceWorkers: 'block' });
  try {
    const reader = await fresh.newPage();
    await setup(reader, edition, copied);
    const article = reader.getByTestId('magazine-article');
    const sources = article.getByRole('region', { name: 'Article sources' });
    await expect(article).toContainText('Revision 1 of 2', { timeout: 30_000 });
    await expect(sources).toContainText('AGT-2715');
    await expect(sources).not.toContainText('AGT-3715');
    await reader.reload();
    await expect(article).toContainText('Revision 1 of 2');
    await reader.getByRole('link', { name: 'Read latest' }).click();
    await expect(article).toContainText('Revision 2 of 2');
    await expect(sources).toContainText('AGT-3715');
    await reader.goBack();
    await expect(article).toContainText('Revision 1 of 2');
    await reader.goForward();
    await expect(article).toContainText('Revision 2 of 2');

    const absolute = new URL(copied);
    await reader.goto(new URL('/#/feed', absolute).href);
    await reader.reload();
    await reader.getByTestId(`studio-tab-magazine:workspace:${workspace.id}`).getByRole('tab').click();
    await expect(article).toContainText('Revision 2 of 2');
  } finally {
    await fresh.close();
  }
});

test('the Team issue cites a frozen revision and browser Back restores its selection', async ({ page }) => {
  await setup(page, { revision: 2 }, '/#/workspace/team/magazine');
  const issue = page.getByTestId('weekly-issue');
  await page.getByRole('button', { name: 'weekly-2026-11-23' }).click();
  const link = issue.getByRole('link', { name: 'Security report' });
  await expect(link).toHaveAttribute('href', `${workspaceMagazine}/${securitySlug}/1?workspace=ws-demo&issue=weekly-2026-11-23`);
  await link.click();
  await expect(page.getByTestId('magazine-article')).toContainText('Revision 1 of 2');
  await page.goBack();
  await expect(link).toBeVisible();
});

test('missing and denied article targets clear the reader and show the same scoped state', async ({ page }) => {
  await setup(page, { revision: 2 }, `/${workspaceMagazine}/${securitySlug}`);
  const article = page.getByTestId('magazine-article');
  await expect(article).toContainText('Revision 2 of 2');
  const articlePaths: string[] = [];
  page.on('request', request => {
    const { pathname } = new URL(request.url());
    if (pathname.startsWith('/api/magazine/')) articlePaths.push(pathname);
  });
  const unavailable = page.getByTestId('magazine-unavailable');
  for (const [hash, label] of [
    [`${workspaceMagazine}/${securitySlug}/99`, 'Demo workspace magazine'],
    ['#/magazine/project%3Aprivate/private-report/1', 'Project magazine'],
  ]) {
    await page.evaluate(hash => { window.location.hash = hash; }, hash);
    await expect(unavailable.getByRole('heading', { name: 'Article unavailable' })).toBeVisible();
    await expect(unavailable).toContainText('This article or revision is unavailable in this magazine.');
    await expect(page.getByRole('link', { name: `← ${label}` })).toBeVisible();
    await expect(article).toHaveCount(0);
    await expect(page.getByTestId('magazine-history')).toHaveCount(0);
    await expect(page.getByTestId('magazine-view')).not.toContainText(/Security report|title and body/);
  }
  expect(articlePaths.filter(path => path.endsWith('/history'))).toEqual([]);
  expect(articlePaths.filter(path => path.endsWith('/read-state'))).toEqual([]);
  await page.goBack();
  await expect(unavailable).toBeVisible();
  await page.getByRole('link', { name: /Demo workspace magazine/ }).click();
  await expect(page.getByTestId('magazine-list')).toBeVisible();
});

test('reading markers follow the account across desktop and phone', async ({ page, browser }) => {
  mkdirSync(resultDir, { recursive: true });
  const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, serviceWorkers: 'block' });
  try {
    const mobile = await phone.newPage();
    const edition = { revision: 1 };
    const state = new Map<string, number>();
    const desktopReader: ReaderFixture = { user: 'first-reader', state, failNext: true };
    await page.addInitScript(() => localStorage.setItem('magazine-seen', JSON.stringify({ 'workspace:ws-demo/security-report': 99 })));
    await setup(page, edition, `/${workspaceMagazine}`, desktopReader);
    await setup(mobile, edition, `/${workspaceMagazine}`, { user: 'first-reader', state });
    const marker = (target: Page, label: string) => target.getByTestId(`magazine-entry-${securitySlug}`)
      .getByText(label, { exact: true });
    const back = (target: Page) => target.getByRole('link', { name: '← Demo workspace magazine' }).click();
    const open = async (target: Page, displayed: number, status: number, pinned = false) => {
      const response = target.waitForResponse(reply => reply.url().endsWith(`/${securitySlug}/read-state`)
        && reply.request().method() === 'POST');
      if (pinned) await target.evaluate(hash => { window.location.hash = hash; }, `${workspaceMagazine}/${securitySlug}/1`);
      else await target.getByTestId(`magazine-entry-${securitySlug}`).click();
      await expect(target.getByTestId('magazine-article')).toContainText(`Revision ${displayed} of ${edition.revision}`);
      const acknowledgement = await response;
      expect(acknowledgement.status()).toBe(status);
      expect(acknowledgement.request().postDataJSON()).toEqual({ revision: displayed });
    };
    const capture = async (label: 'New' | 'Updated') => {
      for (const [target, theme] of [[page, 'light'], [mobile, 'dark']] as const) {
        await setTheme(target, theme);
        await expect(marker(target, label)).toBeVisible();
        await marker(target, label).scrollIntoViewIfNeeded();
        await expect(target.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await target.screenshot({ path: join(resultDir, `magazine-reader-${label.toLowerCase()}-${theme}.png`) });
      }
    };

    await capture('New');
    expect(state.size).toBe(0);
    await open(page, 1, 503);
    await back(page);
    await expect(marker(page, 'New')).toBeVisible();
    await open(page, 1, 200);
    await back(page);
    await mobile.reload();
    for (const target of [page, mobile]) {
      await expect(target.getByTestId(`magazine-entry-${securitySlug}`)).toBeVisible();
      await expect(marker(target, 'New')).toHaveCount(0);
    }

    edition.revision = 2;
    await page.reload();
    await mobile.reload();
    await capture('Updated');
    await open(mobile, 1, 200, true);
    await back(mobile);
    await expect(marker(mobile, 'Updated')).toBeVisible();
    await open(mobile, 2, 200);
    await back(mobile);
    await page.reload();
    for (const target of [page, mobile]) {
      await expect(target.getByTestId(`magazine-entry-${securitySlug}`)).toBeVisible();
      await expect(marker(target, 'Updated')).toHaveCount(0);
      await expect(marker(target, 'New')).toHaveCount(0);
    }

    desktopReader.user = 'second-reader';
    await page.reload();
    await expect(marker(page, 'New')).toBeVisible();
  } finally {
    await phone.close();
  }
});

for (const width of [1280, 390]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`scored workspace magazine at ${width}px in ${theme}`, async ({ page }) => {
      mkdirSync(resultDir, { recursive: true });
      const pageErrors: string[] = [];
      page.on('pageerror', error => pageErrors.push(error.message));
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      await setup(page, { revision: 2 });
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

      await page.evaluate(hash => { window.location.hash = hash; }, `${workspaceMagazine}/${securitySlug}/1`);
      await expect(article).toContainText('Revision 1 of 2');
      await expect(title).toBeInViewport();
      await expectNoOverflow(magazine);
      await page.screenshot({ path: join(resultDir, `magazine-revision-link-${width}-${theme}.png`) });
      await page.evaluate(hash => { window.location.hash = hash; }, `${workspaceMagazine}/${securitySlug}/99`);
      await expect(page.getByTestId('magazine-unavailable')).toBeVisible();
      await expectNoOverflow(magazine);
      await page.screenshot({ path: join(resultDir, `magazine-unavailable-${width}-${theme}.png`) });

      await page.getByRole('link', { name: '← Demo workspace magazine' }).click();
      await magazine.getByRole('button', { name: 'Demo Project' }).click();
      await magazine.getByTestId('magazine-entry-pulse').click();
      await expect(article).toContainText('Revision 2 of 2');
      await page.getByRole('link', { name: '← Demo Project magazine' }).click();
      await expect(page).toHaveURL(url => url.hash === projectHubMagazine);
      await expect(page.getByTestId('project-shell').getByTestId('magazine-entry-pulse')).toBeVisible();
      await page.screenshot({ path: join(resultDir, `magazine-project-hub-return-${width}-${theme}.png`) });
      expect(pageErrors).toEqual([]);
    });
  }
}

async function expectNoOverflow(magazine: Locator): Promise<void> {
  const sizes = await magazine.evaluate(({ scrollWidth, clientWidth }) => ({ scrollWidth, clientWidth }));
  expect(sizes.scrollWidth).toBeLessThanOrEqual(sizes.clientWidth);
}

test('model usage issue keeps its cutoffs and evidence links visible across revisions', async ({ page }) => {
  await setup(page);
  const scope = `workspace:${workspace.id}`;
  const slug = 'model-usage-day-2026-10-25';
  const base = {
    ...baseArticle(scope, slug, 2), kind: 'report', title: 'Model usage · Daily · 2026-10-25',
    summary: 'Observed model requests, cost, coverage and waiting evidence.', sources: [],
  };
  const filter = '/#/workspace/settings/tokens/model-calls&mc=project%3DPROJ-002%26kind%3Dwait%26snapshot%3D5.0';
  await page.route('**/api/magazine**', route => {
    const url = new URL(route.request().url());
    const parts = url.pathname.split('/');
    if (parts.length === 3 && url.searchParams.get('scope') === scope) {
      return route.fulfill({ json: { scope, articles: [base] } });
    }
    if (parts[4] !== slug) return route.fallback();
    if (parts[5] === 'history') return route.fulfill({ json: { revisions: [2, 1]
      .map(revision => ({ revision, at: updatedAt, author, title: base.title })) } });
    const revision = Number(url.searchParams.get('revision')) || 2;
    return route.fulfill({ json: {
      ...base, revision, currentRevision: 2, author, archivedAt: null, revisionAt: updatedAt,
      body: [
        `**Revision ${revision} · Preliminary**`, '',
        'Calendar: Europe/Berlin. UTC window: 2026-10-24 22:00:00Z inclusive to 2026-10-25 23:00:00Z exclusive.',
        `[Structured snapshot](/api/workspace/model-calls/reports?workspaceId=ws-demo&period=day&date=2026-10-25&revision=${revision})`,
        '', '## Usage and cost',
        revision === 1 ? '12 observed requests · 2,150 known tokens · USD unknown priced subtotal.'
          : '14 observed requests · 2,490 known tokens · USD 0.02 priced subtotal.',
        'Price coverage is partial. One source was behind cutoff.', '',
        '## Waiting and repeat evidence',
        `[Waiting responses](${filter}) · 10 observed waiting responses.`,
      ].join('\n'),
    } });
  });

  await page.goto(`/${workspaceMagazine}/${slug}/1`);
  const article = page.getByTestId('magazine-article');
  await expect(article).toContainText('12 observed requests');
  await expect(article).toContainText('2026-10-25 23:00:00Z');
  await expect(article.getByRole('link', { name: 'Structured snapshot' })).toHaveAttribute('href', /revision=1$/);
  await page.getByRole('link', { name: 'Read latest' }).click();
  await expect(article).toContainText('14 observed requests');
  await expect(article.getByRole('link', { name: 'Waiting responses' })).toHaveAttribute('href', filter);

  mkdirSync(resultDir, { recursive: true });
  for (const [width, height] of [[1280, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(resultDir, `model-usage-issue-${width}-${theme}.png`) });
    }
  }
});

test('a Magazine decision source renders and opens its decision record', async ({ page }, testInfo) => {
  await page.route('**/api/decision-records/' + releaseDecision.id, route => route.fulfill({ json: releaseDecision }));
  await setup(page, { revision: 1 }, '/#/magazine/installation/release-decision');
  const sources = page.getByRole('region', { name: 'Article sources' });
  const summary = sources.getByTestId('decision-summary');
  const link = summary.getByRole('link', { name: releaseDecision.id });
  await expect(summary).toContainText(releaseDecision.question);
  await expect(link).toHaveAttribute('href', '#/decisions/' + releaseDecision.id);

  for (const [width, height] of [[1280, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(link).toBeVisible();
      await captureDecisionSurface(sources, testInfo, `magazine-${width}-${theme}.png`);
    }
  }

  await link.click();
  await expect(page).toHaveURL(url => url.hash === '#/decisions/' + releaseDecision.id);
  await expect(page.getByRole('heading', { name: releaseDecision.question })).toBeVisible();
});

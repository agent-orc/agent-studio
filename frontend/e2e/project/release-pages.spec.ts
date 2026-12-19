import { expect, test, type Page } from '@playwright/test';
import { mkdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { setTheme } from '../helpers/theme';

// AGT-4788: release pages render the real release views of this repository
// (e2e/fixtures/release-pages/README.md) and its real CHANGELOG.md.
// AGT-4817: every changed document, guide and instruction carries the AGT-4785
// product state badge from batched GET /api/product-state reads (mocked below).
const PROJECT = 'Agent Studio';
const WATCH = '/fixtures/agent-studio';
const FIXTURES = resolve(__dirname, '..', 'fixtures', 'release-pages');
const fixture = (name: string) => readFileSync(join(FIXTURES, name), 'utf8');
const pages: Record<string, { page: string; section: string }> = {
  '20261101-171556Z': { page: fixture('latest-promotion-page.json'), section: fixture('latest-promotion-changelog-section.md') },
  'develop 2026-12-07': { page: fixture('develop-2026-12-07-page.json'), section: fixture('develop-2026-12-07-changelog-section.md') },
};
const changelog = readFileSync(resolve(__dirname, '..', '..', '..', 'CHANGELOG.md'), 'utf8');

const reply = (body: unknown, status = 200) => ({ status, contentType: 'application/json',
  body: typeof body === 'string' ? body : JSON.stringify(body) });

/** Product state per path: two files changed on develop after the live release, one released only, the rest live. */
const CHANGED_ON_DEVELOP = new Set(['frontend/AGENTS.md', 'docs/start/README.md']);
const RELEASED_ONLY = new Set(['docs/system/domains/tasks.md']);
const productRelease = { id: 'rel-a3b98b11bd4e', version: '20261101-171556Z', commitSha: 'a3b98b11bd4ef2ad685324260da812760dd81fea',
  createdAtUtc: '2026-11-01T17:13:56Z', productVersion: '0.9.5', productTag: 'v0.9.5', commitsAfterTag: 0 };
function productStateEntry(path: string) {
  const production = { environmentId: 'production', name: 'Production', kind: 'production', planned: false,
    release: productRelease, sinceUtc: '2026-11-02T08:00:00Z' };
  if (CHANGED_ON_DEVELOP.has(path)) return { subject: path, kind: 'file', state: 'on-develop', release: productRelease,
    changedAfterRelease: true, plannedNotDeployed: [], environments: [{ ...production, state: 'older' }],
    lastChange: { sha: '900dcff2ab3a4b6668406661cc346f71c8d39877', atUtc: '2026-12-07T23:45:07Z' } };
  if (RELEASED_ONLY.has(path)) return { subject: path, kind: 'file', state: 'released', release: productRelease,
    changedAfterRelease: false, plannedNotDeployed: [],
    environments: [{ ...production, state: 'not-deployed', release: null, sinceUtc: null }] };
  return { subject: path, kind: 'file', state: 'live', release: productRelease, changedAfterRelease: false,
    plannedNotDeployed: [], environments: [{ ...production, state: 'live' }] };
}

async function mockStudio(page: Page) {
  // Playwright matches the newest route first: the catch-all goes first.
  await page.route('**/api/**', route => route.fulfill(reply([])).catch(() => undefined));
  await page.route('**/healthz', route => route.fulfill({ status: 200, body: 'Healthy' }));
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill(reply({
    negotiateVersion: 1, connectionId: 'release-pages-mock', connectionToken: 'release-pages-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  })));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  const project = {
    sourceType: 'local-folder', id: 'PROJ-002', displayName: PROJECT, shortCode: 'AGT', workspaceId: 'ws',
    color: null, cliDefault: null, modelDefault: null, sortOrder: 0, storageLocation: WATCH, repositoryPath: WATCH,
    rootPath: WATCH, repositoryUrl: null, urls: [], ownershipMappings: [], archived: false, createdAt: '2026-08-01T00:00:00Z',
  };
  await page.route('**/api/v1/studio/auth/status', route => route.fulfill(reply({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null })));
  await page.route('**/api/watch-paths**', route => route.fulfill(reply([{ name: PROJECT, path: WATCH, rootPath: WATCH }])));
  await page.route('**/api/v1/studio/board**', route => route.fulfill(reply({ backlog: [], preparation: [], orchestratorPrep: [], ready: [],
    progress: [], failedPickup: [], review: [], autoReview: [], humanReview: [], completed: [], archive: [] })));
  await page.route('**/api/environment', route => route.fulfill(reply({ isDev: false, devTools: {} })));
  await page.route('**/api/v1/studio/runner/status**', route => route.fulfill(reply({ projects: {} })));
  await page.route(/\/workbenches(\?|$)/, route => route.fulfill(reply({ items: [] })));
  await page.route('**/api/usage/cockpit**', route => route.fulfill(reply({}, 503)));
  await page.route('**/api/cli/quota**', route => route.fulfill(reply({ ttlSeconds: 600, snapshots: [] })));
  await page.route('**/api/cli/usage**', route => route.fulfill(reply({ sessions: [] })));
  await page.route(url => url.pathname === '/api/v1/operations/structure', route => route.fulfill(reply({ nodes: [], links: [] })));
  await page.route(url => url.pathname === '/api/v1/operations/structure/library', route => route.fulfill(reply({ registries: [], consumers: [] })));
  await page.route('**/api/diagnostics/api-stalls**', route => route.fulfill(reply({
    status: 'ok', intervalMs: 1000, maxDelayMs: 0, alarmThresholdMs: 1000, alarmWindowMinutes: 5, recent: [] })));
  await page.route('**/api/security/posture', route => route.fulfill(reply({ error: 'permission-denied' }, 403)));
  await page.route('**/api/workspaces/*/quota/admission', route => route.fulfill(reply({ error: 'unavailable' }, 503)));
  await page.route('**/api/v1/workspaces**', route => route.fulfill(reply([{ id: 'ws', displayName: 'Workspace', projects: [project] }])));
  await page.route('**/api/v1/projects', route => route.fulfill(reply([project])));
  await page.route(url => url.pathname === '/api/product-state', route => {
    const query = new URL(route.request().url()).searchParams;
    const paths = (query.get('paths') ?? '').split(',').filter(Boolean);
    return route.fulfill(reply({ project: query.get('project'), availability: 'complete', detail: null,
      computedAtUtc: '2026-12-08T10:00:00Z', branch: 'develop', tip: '900dcff2ab3a4b6668406661cc346f71c8d39877',
      environments: [], releases: [], cards: [], documents: [], paths: paths.map(productStateEntry) }));
  });
  await page.route(/\/api\/projects\/[^/]+\/deploy\/(release-pages|changelog)/, route => {
    const path = decodeURIComponent(new URL(route.request().url()).pathname);
    if (path.endsWith('/deploy/release-pages')) return route.fulfill(reply(fixture('list.json')));
    if (path.endsWith('/deploy/changelog')) return route.fulfill(reply({ path: 'CHANGELOG.md', content: changelog }));
    const release = path.match(/\/deploy\/release-pages\/([^/]+)(\/changelog)?$/);
    const entry = release ? pages[release[1]] : undefined;
    if (!release || !entry) return route.fulfill(reply({ error: `Unknown release '${release?.[1]}'.` }, 404));
    if (!release[2]) return route.fulfill(reply(entry.page));
    const view = JSON.parse(entry.page);
    return route.fulfill(reply({ releaseId: view.release.releaseId, version: view.release.version, changesState: 'ready',
      reason: null, markdown: entry.section }));
  });
  await page.addInitScript(({ project }) => {
    localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({ v: 1,
      tabs: [{ kind: 'hub', projectName: project, section: 'releases' }], activeKey: `hub:${project}` }));
  }, { project: PROJECT });
}

async function capture(page: Page, name: string) {
  const releases = page.getByTestId('release-pages');
  const results = process.env.JOB_RESULTS_DIR;
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await releases.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      if (results) {
        // The view scrolls inside the shell; a viewport as tall as its content captures all of it.
        const height = await releases.evaluate(element => element.scrollHeight);
        await page.setViewportSize({ width, height: Math.min(Math.max(900, height + 160), 7000) });
        mkdirSync(join(results, 'release-pages'), { recursive: true });
        await page.screenshot({ path: join(results, 'release-pages', `${name}-${width}-${theme}.png`) });
        await page.setViewportSize({ width, height: 900 });
      }
    }
  }
}

test('Release pages show what shipped, the generated notes and the changelog with real repository data', async ({ page }) => {
  test.setTimeout(180000);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.clock.setFixedTime(new Date('2026-12-08T10:00:00Z'));
  await mockStudio(page);

  // The readable path form lands on the canonical query route.
  await page.goto('/#/projects/PROJ-002/releases/20261101-171556Z');
  const releases = page.getByTestId('release-pages');
  await expect(releases).toBeVisible({ timeout: 30000 });
  await expect(page).toHaveURL(/#\/projects\/PROJ-002\/releases\?version=20261101-171556Z$/);
  await expect(releases.getByRole('heading', { level: 1 })).toContainText('20261101-171556Z');
  await expect(releases.getByTestId('release-page-facts')).toContainText('a3b98b11b');
  await expect(releases.getByTestId('release-page-facts')).toContainText('20261030-100714Z');
  await expect(releases.getByTestId('release-page-plans')).toContainText('No cards are attributed to this release.');
  const documents = releases.getByTestId('release-page-documents');
  await expect(documents.getByTestId('release-changed-path')).toHaveCount(10);
  await expect(documents.getByRole('link', { name: 'docs/operations/setup/github-app.md' }))
    .toHaveAttribute('href', '#/projects/PROJ-002/wiki?page=operations%2Fsetup%2Fgithub-app.md');
  const instructions = releases.getByTestId('release-page-instructions');
  await expect(instructions.getByRole('link', { name: 'frontend/AGENTS.md' })).toHaveAttribute('href', '#/projects/PROJ-002/steering');
  await expect(instructions).toContainText('No Studio page');
  const badges = releases.getByTestId('release-changed-path-product-state');
  await expect(badges).toHaveCount(12);
  const row = (path: string) => releases.getByTestId('release-changed-path').filter({ hasText: path });
  await expect(row('docs/operations/setup/github-app.md')).toContainText('Live on Production · 0.9.5');
  await expect(row('frontend/AGENTS.md')).toContainText('Changed on develop, not released');
  await expect(row('docs/system/domains/tasks.md')).toContainText('Released · 0.9.5');
  await capture(page, 'latest-promotion-release');

  await releases.getByTestId('release-page-view-notes').click();
  await expect(page).toHaveURL(/version=20261101-171556Z&view=notes$/);
  await expect(releases.getByTestId('release-page-section-markdown')).toContainText('Added guide docs/operations/setup/github-app.md');
  await expect(releases.getByTestId('release-page-section-command'))
    .toHaveText("scripts/release/changelog-section.sh --project 'Agent Studio' --version 20261101-171556Z --changelog CHANGELOG.md");
  await expect(releases.getByTestId('release-page-section-markdown')).not.toContainText('generated-release-section');
  await capture(page, 'latest-promotion-notes');

  await releases.getByRole('link', { name: 'Releases', exact: true }).first().click();
  await expect(releases.getByTestId('release-pages-row')).toHaveCount(2);
  await releases.getByRole('link', { name: 'develop 2026-12-07' }).click();
  await expect(releases.getByTestId('release-page-card')).toHaveCount(25);
  await expect(releases.getByTestId('release-page-figures')).toContainText('25');
  // 143 changed paths: the client splits them into a few batched reads, one badge per row.
  await expect(releases.getByTestId('release-changed-path-product-state')).toHaveCount(143);
  await capture(page, 'develop-2026-12-07-release');

  await releases.getByRole('link', { name: 'Changelog', exact: true }).click();
  await expect(releases.getByTestId('release-pages-changelog')).toContainText('[0.9.5] - 2026-10-04');
  await capture(page, 'changelog');
  expect(errors).toEqual([]);
});

import { expect, test, type Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api } from '../helpers/api';
import { setTheme } from '../helpers/theme';

/**
 * AGT-4786: kind, owner and product state of Wiki pages. Kinds and owners come
 * from the real backend over this repository's docs/ (sidecars, Dossier
 * descriptors and docs/app/wiki-page-rules.json). The product-state answer is
 * mocked so the badges are deterministic; the mock refuses a request line
 * longer than the server's 8 KB limit, and one test lets the Wiki's requests
 * reach the real endpoint. Screenshots with a mocked product state carry
 * `--mocked-state` in their file name.
 *
 * The isolated stack serves the Wiki from a private copy of HEAD. When that
 * checkout lacks this change's rules file, the spec copies it in, then creates
 * a page through `POST /wiki/pages`, which refreshes the Wiki cache and proves
 * that a new page is born with the kind of its folder rule.
 */
test.use({ viewport: { width: 1600, height: 900 } });

interface Stewardship {
  kind: string | null;
  owner: string | null;
  ownerTitle?: string | null;
  kindSource?: string | null;
  ownerSource?: string | null;
}
interface TreeNode {
  type: string;
  relPath: string | null;
  children: TreeNode[];
  stewardship?: Stewardship | null;
}
interface Tree { exists: boolean; root: TreeNode[] }
interface WatchPath { name: string }

const RULES = 'docs/app/wiki-page-rules.json';
const GUIDE = 'operations/setup/getting-started.md';
const CHANGED = 'operations/setup/install.md';
/** Kestrel's default request-line limit. */
const REQUEST_LINE_LIMIT = 8 * 1024;
const RELEASE = {
  id: 'release-e2e', version: '2026.12.07.3', commitSha: 'a'.repeat(40), createdAtUtc: '2026-12-07T10:00:00Z',
  productVersion: '0.9.5', productTag: 'v0.9.5', commitsAfterTag: 0,
};

function output(): string {
  const dir = path.resolve(process.env['JOB_RESULTS_DIR']?.trim() || path.resolve(__dirname, '..', '..', 'playwright-screenshots'),
    'wiki-stewardship');
  fs.mkdirSync(dir, { recursive: true });
  return dir;
}

function slugFor(name: string): string {
  return name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
}

function pages(nodes: readonly TreeNode[]): TreeNode[] {
  return nodes.flatMap(node => node.type === 'folder' ? pages(node.children) : [node]);
}

/** Counts per kind, owner, and unset pages per folder (two levels deep), for the card result. */
function census(tree: Tree) {
  // Pages this spec created are not part of the repository's docs.
  const all = pages(tree.root).filter(node => !node.relPath?.includes('/e2e-stewardship-'));
  const kinds: Record<string, number> = {};
  const owners: Record<string, number> = {};
  const unsetByFolder: Record<string, number> = {};
  for (const page of all) {
    const kind = page.stewardship?.kind ?? 'unset';
    kinds[kind] = (kinds[kind] ?? 0) + 1;
    const owner = page.stewardship?.owner ?? 'none';
    owners[owner] = (owners[owner] ?? 0) + 1;
    if (!page.stewardship?.kind) {
      const segments = (page.relPath ?? '').split('/');
      const folder = segments.length > 2 ? segments.slice(0, 2).join('/') : segments.length === 2 ? segments[0] : '(root)';
      unsetByFolder[folder] = (unsetByFolder[folder] ?? 0) + 1;
    }
  }
  return { pages: all.length, kinds, owners, unsetByFolder };
}

async function mockProductState(page: Page): Promise<void> {
  await page.route(/\/api\/product-state\?/, async route => {
    if (`GET ${route.request().url()} HTTP/1.1`.length > REQUEST_LINE_LIMIT) {
      await route.fulfill({ status: 414, body: 'URI Too Long' });
      return;
    }
    const url = new URL(route.request().url());
    const paths = (url.searchParams.get('paths') ?? '').split(',').filter(Boolean);
    const production = { environmentId: 'prod', name: 'Production', kind: 'production', planned: false };
    const entry = (subject: string) => {
      if (subject === `docs/${CHANGED}`)
        return { subject, kind: 'file', state: 'on-develop', release: RELEASE, changedAfterRelease: true,
          environments: [{ ...production, state: 'older', release: RELEASE, sinceUtc: '2026-12-07T10:00:00Z' }],
          plannedNotDeployed: [], lastChange: { sha: 'b'.repeat(40), atUtc: '2026-12-08T09:00:00Z' } };
      if (subject.startsWith('docs/operations/setup/'))
        return { subject, kind: 'file', state: 'live', release: RELEASE, changedAfterRelease: false,
          environments: [{ ...production, state: 'live', release: RELEASE, sinceUtc: '2026-12-07T10:00:00Z' }],
          plannedNotDeployed: [] };
      return { subject, kind: 'file', state: 'on-develop', release: null, changedAfterRelease: false,
        environments: [], plannedNotDeployed: [] };
    };
    await route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        project: url.searchParams.get('project'), availability: 'complete', detail: null,
        computedAtUtc: '2026-12-08T10:00:00Z', branch: 'develop', tip: 'c'.repeat(40),
        environments: [], releases: [], cards: [], documents: [], paths: paths.map(entry),
      }),
    });
  });
}

test.describe('Wiki kind, owner and product state (AGT-4786)', () => {
  let projectName = '';
  let tree: Tree | null = null;

  test.beforeAll(async () => {
    for (const candidate of await api<WatchPath[]>('/api/watch-paths')) {
      const candidateTree = await api<Tree>(`/api/projects/${encodeURIComponent(candidate.name)}/wiki/tree`);
      if (pages(candidateTree.root ?? []).some(node => node.relPath === GUIDE)) {
        projectName = candidate.name;
        break;
      }
    }
    expect(projectName, `a project whose Wiki has ${GUIDE}`).not.toBe('');

    const rules = fs.readFileSync(path.resolve(__dirname, '..', '..', '..', RULES), 'utf8');
    const checkout = process.env['PW_E2E_CHECKOUT']?.trim();
    if (checkout) {
      const staged = path.join(checkout, RULES);
      if (!fs.existsSync(staged) || fs.readFileSync(staged, 'utf8') !== rules) fs.writeFileSync(staged, rules);
    }
    const created = `operations/setup/e2e-stewardship-${Date.now().toString(36)}.md`;
    await api(`/api/projects/${encodeURIComponent(projectName)}/wiki/pages`, {
      method: 'POST', body: JSON.stringify({ relPath: created, content: '# E2E stewardship page\n' }),
    });
    tree = await api<Tree>(`/api/projects/${encodeURIComponent(projectName)}/wiki/tree`);
    const createdNode = pages(tree.root).find(node => node.relPath === created);
    expect(createdNode?.stewardship?.kind, 'a new page gets the kind of its folder rule').toBe('guide');
    expect(createdNode?.stewardship?.kindSource).toBe('sidecar');
    expect(createdNode?.stewardship?.ownerSource, 'its owner keeps following the rules').toBe('folder-rule');
  });

  test('the real tree carries kinds and owners from sidecars, Dossiers and folder rules', async () => {
    const all = pages(tree!.root);
    const guide = all.find(node => node.relPath === GUIDE)!;
    expect(guide.stewardship?.kind).toBe('guide');
    expect(guide.stewardship?.owner).toBe('operations-warden');
    expect(all.find(node => node.relPath === 'system/architecture/decisions/adr-archive.md')?.stewardship?.kind)
      .toBe('decision');
    expect(all.every(node => !!node.stewardship?.owner)).toBe(true);
    fs.writeFileSync(path.join(output(), 'wiki-stewardship-census.json'), JSON.stringify(census(tree!), null, 2));
  });

  test('the Wiki reads the product state of every page from the real endpoint', async ({ page }) => {
    const asked = new Set<string>();
    const statuses: number[] = [];
    page.on('response', response => {
      const url = new URL(response.url());
      if (url.pathname !== '/api/product-state') return;
      statuses.push(response.status());
      for (const subject of (url.searchParams.get('paths') ?? '').split(',').filter(Boolean)) asked.add(subject);
    });
    await page.goto(`/#/projects/${slugFor(projectName)}/wiki?page=${encodeURIComponent(GUIDE)}`);
    await expect(page.getByTestId('project-wiki-section')).toBeVisible({ timeout: 30_000 });
    const expected = pages(tree!.root).map(node => `docs/${node.relPath}`);
    await expect.poll(() => expected.filter(subject => !asked.has(subject)).length, { timeout: 60_000 }).toBe(0);
    expect(statuses.length, 'a long Wiki is read in several bounded requests').toBeGreaterThan(1);
    expect(statuses.every(status => status === 200), `statuses ${statuses.join(',')}`).toBe(true);
  });

  test('tree, Guide header and a page changed after the live release', async ({ page }) => {
    test.setTimeout(180_000);
    await mockProductState(page);
    const dir = output();
    for (const theme of ['light', 'dark'] as const) {
      await page.goto(`/#/projects/${slugFor(projectName)}/wiki?page=${encodeURIComponent(GUIDE)}`);
      await setTheme(page, theme);
      const section = page.getByTestId('project-wiki-section');
      await expect(section).toBeVisible({ timeout: 30_000 });

      const header = page.getByTestId('project-wiki-page-stewardship');
      await expect(header.getByTestId('project-wiki-page-stewardship-kind')).toHaveText('Guide', { timeout: 30_000 });
      await expect(header).toContainText('Operations warden');
      await expect(header).toContainText('Live on Production · 0.9.5');
      await page.locator('.pwiki__reader-head').screenshot({ path: path.join(dir, `guide-header-${theme}--mocked-state.png`) });

      // The tree row of the open page shows its kind chip and compact badge.
      await page.getByTestId(`project-wiki-file-${GUIDE}`).scrollIntoViewIfNeeded();
      await expect(page.getByTestId(`project-wiki-stewardship-${GUIDE}`)).toBeVisible();
      await expect(page.getByTestId(`project-wiki-stewardship-${CHANGED}-kind`)).toHaveText('Guide');
      // The chips never push the tree into a sideways scroll.
      expect(await page.locator('.pwiki__rows').evaluate(rows => rows.scrollWidth - rows.clientWidth)).toBeLessThanOrEqual(1);
      await page.getByTestId('project-wiki-tree').screenshot({ path: path.join(dir, `tree-kind-chips-${theme}--mocked-state.png`) });

      // Filters: Guide pages owned by the operations warden, then those changed after the release.
      await page.getByTestId('project-wiki-filter-kind').selectOption('guide');
      await page.getByTestId('project-wiki-filter-owner').selectOption('operations-warden');
      await page.getByTestId('project-wiki-filter-product-state').selectOption('changed-after-release');
      await expect(page.getByTestId(`project-wiki-file-${CHANGED}`)).toBeVisible();
      await expect(page.getByTestId(`project-wiki-file-${GUIDE}`)).toHaveCount(0);
      await page.getByTestId('project-wiki-tree').screenshot({ path: path.join(dir, `tree-filtered-${theme}--mocked-state.png`) });

      await page.getByTestId(`project-wiki-file-${CHANGED}`).click();
      const changedHeader = page.getByTestId('project-wiki-page-stewardship');
      await expect(changedHeader).toContainText('Changed on develop, not released', { timeout: 30_000 });
      await page.locator('.pwiki__reader-head').screenshot({ path: path.join(dir, `changed-after-release-header-${theme}--mocked-state.png`) });
      await page.getByTestId('project-wiki-filter-clear').click();
    }

    // The folder list at full width, and the Guide header in the 1024 px row.
    await page.goto(`/#/projects/${slugFor(projectName)}/wiki?folder=${encodeURIComponent('operations/setup')}`);
    await setTheme(page, 'light');
    await expect(page.getByTestId(`wiki-folder-stewardship-${GUIDE}-kind`)).toHaveText('Guide', { timeout: 30_000 });
    await page.getByTestId('project-wiki-section').screenshot({ path: path.join(dir, 'folder-list-1600-light--mocked-state.png') });
    await page.setViewportSize({ width: 1024, height: 768 });
    await page.goto(`/#/projects/${slugFor(projectName)}/wiki?page=${encodeURIComponent(GUIDE)}`);
    await setTheme(page, 'light');
    await expect(page.getByTestId('project-wiki-page-stewardship')).toContainText('Live on Production · 0.9.5', { timeout: 30_000 });
    await page.locator('.pwiki__reader-head').screenshot({ path: path.join(dir, 'guide-header-1024-light--mocked-state.png') });
  });
});

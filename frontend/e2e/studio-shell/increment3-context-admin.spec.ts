import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5022: the Context and Administration areas from prototype Increment 3 on
 * the isolated demo stack (`npm run e2e` selects the demo profile for this
 * file). Documents opens as a board by state, Wiki and Instructions are pages
 * whose project the header picker chooses, Users, Installation and Workspace
 * settings are pages instead of the settings overlay (whose routes forward to
 * them), and Style system opens inside the shell. The pages are
 * captured in both themes at 1440 and 390 px beside the matching prototype
 * view from docs/design.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5022'), 'increment3-context-admin');
const PROTOTYPE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'prototype-inc3', 'index.html');

const VIEWS = [
  { name: 'documents', nav: 'documents', prototype: '#documents', ready: 'document-board' },
  { name: 'wiki', nav: 'wiki', prototype: '#wiki/folders', ready: 'project-wiki-tree' },
  { name: 'instructions', nav: 'instructions', prototype: '#instructions', ready: 'prompt-admin-panel' },
  { name: 'users', nav: 'users', prototype: '#users', ready: 'access-area' },
  { name: 'installation', nav: 'installation', prototype: '#installation', ready: 'installation-overview' },
  { name: 'settings', nav: 'settings', prototype: '#settings/models', ready: 'settings-overview' },
] as const;

const WIDTHS = [1440, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/overview');
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
});

/** Click a sidebar item; below 820 px the sidebar is a drawer, opened first. */
async function nav(page: Page, item: string, ready: string): Promise<void> {
  // The demo opens on All projects. The Wiki tree belongs to a single project.
  if (item === 'wiki') {
    await page.getByTestId('studio-project-picker-trigger').click();
    await page.locator('[data-testid^="studio-project-picker-item-"]:not([data-testid="studio-project-picker-item-__all__"])').first().click();
  }
  const entry = page.getByTestId(`studio-nav-${item}`);
  if (!(await entry.isVisible())) await page.getByTestId('studio-nav-menu').click();
  await entry.click();
  await expect(page.getByTestId(ready).first()).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId(`studio-nav-${item}`)).toHaveAttribute('aria-current', 'page');
}

const hash = (page: Page) => new URL(page.url()).hash;

async function settle(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  await page.waitForTimeout(400);
}

test('Documents opens the board by state with kind filters and search; a card opens its document', async ({ page }) => {
  await nav(page, 'documents', 'document-board');
  expect(hash(page)).toBe('#/workbenches?board=1');
  const board = page.getByTestId('document-board');
  // State lanes in Increment 3 order; an empty Draft lane is a rail.
  const lanes = board.locator('[data-document-column]');
  await expect(lanes).toHaveCount(5);
  expect(await lanes.evaluateAll(cells => cells.map(cell => cell.getAttribute('data-document-column'))))
    .toEqual(['draft', 'proposed', 'in-delivery', 'current', 'archived']);
  const draftCards = await board.locator('[data-document-column="draft"] [data-document-id]').count();
  await expect(board.getByTestId('document-board-draft-rail')).toHaveCount(draftCards === 0 ? 1 : 0);

  const cards = board.locator('[data-document-id]');
  const all = await cards.count();
  expect(all).toBeGreaterThan(0);
  const kinds = board.locator('[data-testid^="document-filter-kind-"]');
  expect(await kinds.count()).toBeGreaterThan(0);
  await kinds.first().click();
  expect(decodeURIComponent(hash(page))).toContain('kind=');
  await kinds.first().click();

  const title = (await board.locator('.document-title').first().innerText()).trim();
  await board.getByRole('searchbox', { name: 'Search documents' }).fill(title);
  await expect(cards.first()).toContainText(title);
  expect(await cards.count()).toBeLessThanOrEqual(all);
  await board.locator('.document-title').first().click();
  await expect(page.getByTestId('workbench-viewer')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('studio-nav-documents')).toHaveAttribute('aria-current', 'page');

  // List remains available through its direct link.
  await page.goto('/#/workbenches?view=list');
  await expect(page.getByTestId('workbench-overview')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('document-board')).toHaveCount(0);
});

test('Wiki and Instructions are pages whose project the header picker chooses', async ({ page }) => {
  await nav(page, 'wiki', 'project-wiki-tree');
  // Own page: no project hub rail around the wiki.
  await expect(page.getByTestId('project-shell')).toHaveCount(0);
  await expect(page.getByTestId('project-shell-panel-wiki')).toBeVisible();
  const wikiHash = hash(page);
  expect(wikiHash).toMatch(/^#\/projects\/[^/]+\/wiki/);

  const trigger = page.getByTestId('studio-project-picker-trigger');
  await trigger.click();
  const rows = page.locator('[data-testid^="studio-project-picker-item-"]:not([data-testid="studio-project-picker-item-__all__"])');
  await expect(rows.first()).toBeVisible();
  const names = await rows.evaluateAll(items => items.map(item => item.getAttribute('data-testid')!.slice('studio-project-picker-item-'.length)));
  const current = (await trigger.innerText()).trim();
  const other = names.find(name => !current.includes(name));
  if (other) {
    await page.getByTestId(`studio-project-picker-item-${other}`).click();
    await expect(page.getByTestId('project-shell-panel-wiki')).toBeVisible({ timeout: 30_000 });
    await expect.poll(() => hash(page)).not.toBe(wikiHash);
    await expect(trigger).toContainText(other);
  } else {
    await page.keyboard.press('Escape');
  }

  await nav(page, 'instructions', 'prompt-admin-panel');
  expect(hash(page)).toMatch(/^#\/instructions(\?project=[a-z0-9-]+)?$/);
  await trigger.click();
  await page.getByTestId('studio-project-picker-item-__all__').click();
  await expect.poll(() => hash(page)).toBe('#/instructions');
  await expect(trigger).toContainText('All projects');
  await expect(page.getByTestId('prompt-admin-panel')).toBeVisible();
  await trigger.click();
  const first = names[0];
  await page.getByTestId(`studio-project-picker-item-${first}`).click();
  await expect.poll(() => hash(page)).toMatch(/^#\/instructions\?project=[a-z0-9-]+$/);
  await expect(trigger).toContainText(first);
  await expect(page.getByTestId('studio-nav-instructions')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('prompt-admin-panel')).toBeVisible();
});

test('Users, Installation and Workspace settings are pages; the overlay routes forward to them', async ({ page }) => {
  await nav(page, 'users', 'access-area');
  expect(hash(page)).toBe('#/users');
  await expect(page.getByTestId('studio-view-title')).toHaveText('Users');
  await expect(page.getByTestId('workspace-settings-rail')).toHaveCount(0);

  await nav(page, 'installation', 'installation-overview');
  expect(hash(page)).toBe('#/installation');
  await expect(page.getByTestId('studio-view-title')).toHaveText('Installation');

  await nav(page, 'settings', 'settings-overview');
  expect(hash(page)).toBe('#/workspace/settings');
  await expect(page.getByTestId('workspace-settings-rail-overview')).toHaveAttribute('aria-current', 'page');
  await page.getByTestId('workspace-settings-rail-caps').click();
  await expect(page.getByTestId('cli-admin-panel')).toBeVisible({ timeout: 30_000 });
  expect(hash(page)).toBe('#/workspace/settings/caps');
  await page.getByTestId('workspace-settings-rail-appearance').click();
  await expect(page.getByTestId('appearance-settings')).toBeVisible();
  for (const [from, to, item] of [
    ['#/workspace/settings/access', '#/users', 'users'],
    ['#/workspace/settings/first-run', '#/installation/setup', 'installation'],
    ['#/workspace/settings/prompts', '#/instructions', 'instructions'],
    ['#/settings', '#/workspace/settings', 'settings'],
  ] as const) {
    await page.goto(`/${from}`);
    await expect.poll(() => hash(page)).toBe(to);
    await expect(page.getByTestId(`studio-nav-${item}`)).toHaveAttribute('aria-current', 'page');
  }
});

test('Style system opens inside Studio and offers the component catalogue', async ({ page, context }) => {
  await nav(page, 'style-system', 'studio-view-title');
  await expect(page).toHaveURL(/#\/style-system$/);
  await expect(page.getByRole('heading', { name: 'Style system', level: 1 })).toBeVisible();
  const link = page.getByRole('link', { name: 'Component catalogue' });
  await expect(link).toHaveAttribute('href', '/catalogue/index.html');
  const [catalogue] = await Promise.all([context.waitForEvent('page'), link.click()]);
  await catalogue.waitForLoadState('domcontentloaded');
  await expect(catalogue.getByRole('heading', { name: 'Components', level: 1 })).toBeVisible({ timeout: 30_000 });
  await expect(catalogue.getByTestId('specimen')).toBeVisible();
  await catalogue.close();
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the Context and Administration pages in ${theme} at ${width} px beside the prototype`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      await setTheme(page, theme);

      for (const view of VIEWS) {
        await nav(page, view.nav, view.ready);
        await settle(page);
        await page.screenshot({ path: resolve(RESULTS, `${view.name}-after-${width}-${theme}.png`) });
      }

      const prototype = await page.context().newPage();
      await prototype.setViewportSize({ width, height });
      for (const view of VIEWS) {
        await prototype.goto(`${pathToFileURL(PROTOTYPE).href}${view.prototype}`);
        await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
        await prototype.waitForTimeout(300);
        await prototype.screenshot({ path: resolve(RESULTS, `prototype-${view.name}-${width}-${theme}.png`) });
      }
      await prototype.close();
    });
  }
}

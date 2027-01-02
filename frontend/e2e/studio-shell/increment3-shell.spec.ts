import { expect, test, type Page, type Request } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5019: the Studio shell from prototype Increment 3 on the isolated demo
 * stack (`npm run e2e` selects the demo profile for this file). It checks the
 * sidebar groups, that the retired layout chrome is gone even with a stored
 * value of the retired layout flag, that Inter and JetBrains Mono load from
 * the app's own assets, and captures the changed views in both themes at
 * 1440 and 390 px beside the matching prototype view from docs/design.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5019'), 'increment3-shell');
const PROTOTYPE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'prototype-inc3', 'index.html');
const FONT_HOSTS = /fonts\.googleapis\.com|fonts\.gstatic\.com|rsms\.me|fonts\.bunny\.net|use\.typekit\.net|api\.fontshare\.com/i;

/** Studio view, the prototype route that shows the same area, and the sidebar item that owns it. */
const VIEWS = [
  { name: 'overview', hash: '#/overview', prototype: '#overview', item: 'overview' },
  { name: 'taskboard', hash: '#/board', prototype: '#tasks', item: 'taskboard' },
  { name: 'projects', hash: '#/projects', prototype: '#projects', item: 'projects' },
  { name: 'decisions', hash: '#/decisions/activity', prototype: '#decisions/activity', item: 'decisions' },
  { name: 'delivery', hash: '#/workspace/deployments', prototype: '#delivery/environments', item: 'delivery' },
  { name: 'settings', hash: '#/workspace/settings', prototype: '#settings/models', item: 'settings' },
] as const;

const WIDTHS = [1440, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(() => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
});

async function openStudio(page: Page, hash: string): Promise<void> {
  await page.goto(`/${hash}`);
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('studio-view-title')).toBeVisible();
}

async function settle(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  await page.waitForTimeout(400);
}

test('shows the Increment 3 sidebar, header and footer and none of the retired chrome', async ({ page }) => {
  // A stored value of the retired layout flag must have no effect.
  await page.addInitScript(() => {
    try { localStorage.setItem('atp.flag.vsCodeLayout', '0'); } catch { /* storage blocked */ }
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await openStudio(page, '#/board');

  const groups = page.locator('[data-testid^="studio-nav-group-"]');
  await expect(groups).toHaveCount(4);
  const layout = await groups.evaluateAll(nodes => nodes.map(group => ({
    label: group.querySelector('.studio-nav__group-label')?.textContent?.trim(),
    items: Array.from(group.querySelectorAll('.studio-nav__label')).map(label => label.textContent?.trim()),
  })));
  expect(layout).toEqual([
    { label: 'Work', items: ['Overview', 'Journal', 'Taskboard', 'Projects', 'Goals', 'Decisions', 'Progress & Story', 'Benchmark', 'Chat'] },
    { label: 'Context', items: ['Documents', 'Wiki', 'Team', 'Instructions'] },
    { label: 'Run', items: ['Development', 'Delivery', 'Builds & tests', 'Code quality', 'Operations', 'Insights'] },
    { label: 'Administration', items: ['Users', 'Installation', 'Workspace settings', 'Style system'] },
  ]);
  await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page');

  const sidebar = await page.getByTestId('studio-sidebar').boundingBox();
  expect(Math.round(sidebar!.width)).toBe(212);
  await expect(page.getByTestId('studio-titlebar')).toBeVisible();
  await expect(page.getByTestId('studio-global-search-trigger')).toBeVisible();
  await expect(page.getByTestId('studio-project-picker-trigger')).toBeVisible();
  await expect(page.getByTestId('studio-titlebar-account')).toBeVisible();
  await expect(page.getByTestId('studio-statusbar')).toBeVisible();
  await expect(page.getByTestId('status-bar')).toBeVisible();

  for (const retired of ['studio-activity-bar', 'studio-tabbar', 'studio-tablist', 'app-root-legacy', 'kanban-dashboard', 'devtools-menu-trigger']) {
    await expect(page.getByTestId(retired)).toHaveCount(0);
  }
  await expect(page.locator('app-studio-navigation-header')).toHaveCount(0);

  // The collapsed rail is a stored preference.
  await page.getByTestId('studio-sidebar-collapse').click();
  await expect.poll(async () => Math.round((await page.getByTestId('studio-sidebar').boundingBox())!.width)).toBe(56);
  await page.reload();
  await expect(page.getByTestId('studio-sidebar')).toHaveClass(/studio-nav--rail/);
  await page.getByTestId('studio-sidebar-collapse').click();
  await expect(page.getByTestId('studio-sidebar')).not.toHaveClass(/studio-nav--rail/);
});

test('loads Inter and JetBrains Mono from the app and requests no font host', async ({ page }) => {
  const requests: string[] = [];
  page.on('request', (request: Request) => { requests.push(request.url()); });
  await page.setViewportSize({ width: 1440, height: 900 });
  await openStudio(page, '#/board');
  await settle(page);

  const fonts = await page.evaluate(async () => {
    await document.fonts.load('16px Inter');
    await document.fonts.load('16px "JetBrains Mono"');
    return {
      inter: document.fonts.check('16px Inter'),
      mono: document.fonts.check('16px "JetBrains Mono"'),
      body: getComputedStyle(document.body).fontFamily,
      faces: Array.from(document.fonts).filter(face => face.status === 'loaded').map(face => face.family.replace(/"/g, '')),
    };
  });
  expect(fonts.inter).toBe(true);
  expect(fonts.mono).toBe(true);
  expect(fonts.body).toMatch(/^Inter\b|^"Inter"/);
  expect(fonts.faces).toEqual(expect.arrayContaining(['Inter', 'JetBrains Mono']));

  const origin = new URL(page.url()).origin;
  const fontRequests = requests.filter(url => /\.woff2?(\?|$)/i.test(url));
  writeFileSync(resolve(RESULTS, 'network-log.json'), JSON.stringify({ origin, fontRequests, requests }, null, 2));
  expect(requests.filter(url => FONT_HOSTS.test(url))).toEqual([]);
  expect(fontRequests.length).toBeGreaterThan(0);
  for (const url of fontRequests) expect(new URL(url).origin).toBe(origin);
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the changed views in ${theme} at ${width} px beside the prototype`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      await openStudio(page, '#/board');
      await setTheme(page, theme);

      for (const view of VIEWS) {
        await openStudio(page, view.hash);
        if (width > 820) {
          await expect(page.getByTestId(`studio-nav-${view.item}`)).toHaveAttribute('aria-current', 'page');
        }
        await settle(page);
        await page.screenshot({ path: resolve(RESULTS, `${view.name}-${theme}-${width}.png`) });
      }

      if (width === 390) {
        // The sidebar is a drawer on a phone.
        await openStudio(page, '#/board');
        await expect(page.getByTestId('studio-sidebar')).toBeHidden();
        await page.getByTestId('studio-nav-menu').click();
        await expect(page.getByTestId('studio-sidebar')).toBeVisible();
        await settle(page);
        await page.screenshot({ path: resolve(RESULTS, `sidebar-drawer-${theme}-${width}.png`) });
        await page.getByTestId('studio-nav-decisions').click();
        await expect(page.getByTestId('studio-sidebar')).toBeHidden();
      } else {
        await openStudio(page, '#/board');
        await page.getByTestId('studio-sidebar-collapse').click();
        await settle(page);
        await page.screenshot({ path: resolve(RESULTS, `taskboard-rail-${theme}-${width}.png`) });
        await page.getByTestId('studio-sidebar-collapse').click();
      }

      // The Taskboard filter panel replaced the activity-bar Filters panel.
      await openStudio(page, '#/board');
      await page.getByTestId('studio-board-filters-toggle').click();
      await expect(page.getByTestId('studio-board-filters')).toBeVisible();
      await settle(page);
      await page.screenshot({ path: resolve(RESULTS, `taskboard-filters-${theme}-${width}.png`) });
      await page.getByTestId('studio-board-filters-toggle').click();
      await expect(page.getByTestId('studio-board-filters')).toHaveCount(0);

      const prototype = await page.context().newPage();
      await prototype.setViewportSize({ width, height });
      for (const view of VIEWS) {
        await prototype.goto(`${pathToFileURL(PROTOTYPE).href}${view.prototype}`);
        await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
        await prototype.waitForTimeout(300);
        await prototype.screenshot({ path: resolve(RESULTS, `prototype-${view.name}-${theme}-${width}.png`) });
      }
      await prototype.close();
    });
  }
}

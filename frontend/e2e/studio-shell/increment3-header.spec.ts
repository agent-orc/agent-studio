import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import type { RegistryProjectSummary } from '../../src/app/models/task.model';
import { setTheme } from '../helpers/theme';

const ENGINEERING = 'Studio Engineering and Product Development';
const OPERATIONS = 'Platform Operations';
const LONG_PROJECT = 'Demo App Reporting and Analytics for Operations';
const COMMIT = 'abcdef0123456789'.repeat(3).slice(0, 40);
const PROTOTYPE = resolve(__dirname, '../../../docs/design/prototype-inc3/index.html');

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', video: 'off', trace: 'off' });

test.describe('demo workspace scope', () => {
  test.beforeEach(async ({ page }) => {
    test.skip(process.env['PW_E2E_PROFILE'] !== 'demo', 'Uses the two projects from the isolated demo stack.');
    const response = await page.request.get('/api/v1/projects');
    expect(response.ok()).toBe(true);
    const projects = (await response.json() as RegistryProjectSummary[]).map(project => ({
      ...project,
      displayName: project.displayName === 'Demo App' ? LONG_PROJECT : project.displayName,
      workspaceId: project.displayName === 'Demo App' ? 'ws-engineering' : 'ws-operations',
    }));
    const workspaces = [
      { id: 'ws-engineering', displayName: ENGINEERING, sortOrder: 0, isDefault: true },
      { id: 'ws-operations', displayName: OPERATIONS, sortOrder: 1, isDefault: false },
    ].map(workspace => ({ ...workspace, projects: projects.filter(project => project.workspaceId === workspace.id) }));
    await page.route(/\/api\/v1\/projects(?:\?|$)/, route => route.fulfill({ json: projects }));
    await page.route(/\/api\/v1\/workspaces(?:\?|$)/, route => route.fulfill({ json: workspaces }));
    await page.route('**/api/system/version', route => route.fulfill({ json: { version: '1.2.3', commit: COMMIT } }));
    await page.route('**/api/develop-states', route => route.fulfill({
      json: [{ project: 'Demo App', developState: 'green', lastGreenSha: COMMIT }],
    }));
  });

  test('scopes project choices by workspace and uses the sidebar Decisions route from Needs you', async ({ page }) => {
    await page.goto('/#/overview');
    const workspace = page.getByTestId('studio-workspace-picker-trigger');
    const workspaceName = page.getByTestId('studio-titlebar-active-workspace');
    const project = page.getByTestId('studio-project-picker-trigger');
    const projects = page.getByRole('menu', { name: 'Project picker' });
    const scopes = page.getByRole('menu', { name: 'Workspace picker' });

    // AGT-5115: without a stored choice the default is the workspace with the most running cards;
    // the renamed project leaves Engineering without cards here, so choose it explicitly.
    await expect(workspaceName).not.toContainText('All workspaces');
    await workspace.click();
    await scopes.getByRole('menuitem', { name: ENGINEERING }).click();
    await expect(workspaceName).toContainText(ENGINEERING);
    await project.click();
    await expect(projects.getByRole('menuitem')).toHaveCount(2);
    await expect(projects.getByRole('menuitem', { name: LONG_PROJECT + ' (DEMO)', exact: true })).toBeVisible();
    await expect(projects.getByRole('menuitem', { name: 'All projects', exact: true })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(project).toBeFocused();

    await workspace.press('Enter');
    await expect(scopes.getByRole('menuitem')).toHaveText([ENGINEERING, OPERATIONS, 'All workspaces', 'Overview of all workspaces']);
    await scopes.getByRole('menuitem', { name: OPERATIONS }).click();
    await expect(workspaceName).toContainText(OPERATIONS);
    await expect(page).toHaveURL(/#\/overview$/);
    await project.click();
    await expect(projects.getByRole('menuitem')).toHaveCount(2);
    await projects.getByRole('menuitem', { name: 'Demo Platform (PLAT)' }).click();
    await expect(page).toHaveURL(/#\/projects\/demo-platform\/board$/);
    await page.reload();
    await expect(workspaceName).toContainText(OPERATIONS);
    await expect(project).toContainText('Demo Platform (PLAT)');

    await workspace.click();
    await scopes.getByRole('menuitem', { name: ENGINEERING }).click();
    await expect(project).toContainText('All projects');
    await expect(workspaceName).toContainText(ENGINEERING);

    await page.getByTestId('studio-nav-decisions').click();
    await expect(page).toHaveURL(/#\/decisions$/);
    const sidebarUrl = page.url();
    await page.getByTestId('studio-nav-overview').click();
    await page.getByTestId('studio-attention-trigger').press('Enter');
    await expect(page).toHaveURL(sidebarUrl);
    await expect(page.getByTestId('decisions-area')).toHaveAttribute('data-view', 'needs');
    await expect(workspaceName).toContainText(ENGINEERING);

    // AGT-5402: the live state is one button; its panel leads to Delivery.
    const deploy = page.getByTestId('studio-live-deploy');
    await expect(deploy).toHaveText('Live 1.2.3');
    await deploy.click();
    await expect(page.getByTestId('studio-live-commit')).toHaveText(COMMIT.slice(0, 12));
    await page.getByTestId('studio-live-open-delivery').click();
    await expect(page.getByTestId('studio-nav-delivery')).toHaveAttribute('aria-current', 'page');
  });

  test('keeps the workspace name clear of the header tools and offline banner', async ({ page, context }, testInfo) => {
    test.setTimeout(120_000);
    const results = process.env['JOB_RESULTS_DIR'] ?? testInfo.outputDir;
    mkdirSync(results, { recursive: true });
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ status: 503 }));
    await page.goto('/#/projects/demo-app/board');
    await expect(page.getByTestId('offline-banner')).toBeVisible();
    await expect(page.getByTestId('studio-titlebar-active-workspace')).toHaveText(ENGINEERING);
    await expect(page.getByTestId('studio-project-picker-trigger')).toContainText(LONG_PROJECT);
    await page.getByTestId('studio-live-deploy').click();
    await expect(page.getByTestId('board-develop-state')).toContainText('Develop green');
    await page.keyboard.press('Escape');

    const prototype = await context.newPage();
    await prototype.goto(pathToFileURL(PROTOTYPE).href + '#tasks');
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.evaluate(() => document.fonts.ready);
      await checkLayout(page);
      // AGT-5402: the place takes at most a third of the row; the project label keeps a nine-character stem.
      const projectName = (await page.getByTestId('studio-titlebar-project-name').boundingBox())!;
      expect(projectName.width).toBeGreaterThan(56);
      // AGT-5115: with a project selected the pickers and the tools share one row at 1440 px.
      const scope = (await page.getByTestId('studio-project-picker-trigger').boundingBox())!;
      const tools = (await page.getByTestId('studio-global-search-trigger').boundingBox())!;
      expect(Math.abs((scope.y + scope.height / 2) - (tools.y + tools.height / 2))).toBeLessThan(8);
      await page.screenshot({ path: resolve(results, `header-taskboard-${theme}.png`) });
      await page.getByTestId('studio-workspace-picker-trigger').click();
      await expect(page.getByRole('menu', { name: 'Workspace picker' })).toBeVisible();
      await page.screenshot({ path: resolve(results, `header-workspace-picker-${theme}.png`) });
      await page.keyboard.press('Escape');
      await page.getByTestId('studio-project-picker-trigger').click();
      await expect(page.getByRole('menu', { name: 'Project picker' })).toBeVisible();
      await page.screenshot({ path: resolve(results, `header-project-picker-${theme}.png`) });
      await page.keyboard.press('Escape');
      await page.mouse.move(10, 850);
      await page.getByTestId('studio-project-picker-trigger').blur();

      await prototype.evaluate(value => document.documentElement.setAttribute('data-theme', value), theme);
      await prototype.screenshot({ path: resolve(results, `header-taskboard-prototype-${theme}.png`) });
    }
    await prototype.close();
    await page.setViewportSize({ width: 1024, height: 900 });
    await checkLayout(page);
    expect(errors).toEqual([]);
  });
});

async function checkLayout(page: Page): Promise<void> {
  const titlebar = page.getByTestId('studio-titlebar');
  const banner = page.getByTestId('offline-banner');
  const header = (await titlebar.boundingBox())!;
  const warning = (await banner.boundingBox())!;
  expect(warning.y).toBeGreaterThanOrEqual(header.y + header.height);
  // AGT-5402: a long workspace name ends with an ellipsis inside its button instead of wrapping.
  const crumb = page.getByTestId('studio-titlebar-active-workspace');
  expect(await crumb.evaluate(label => getComputedStyle(label).whiteSpace)).toBe('nowrap');
  const controls = await Promise.all([
    'studio-workspace-overview', 'studio-workspace-picker-trigger', 'studio-project-picker-trigger', 'studio-global-search-trigger',
    'studio-live-deploy', 'studio-titlebar-account', 'studio-attention-trigger',
  ].map(async id => {
    const control = page.getByTestId(id);
    await expect(control).toBeVisible();
    return { id, ...(await control.boundingBox())! };
  }));
  for (const [index, a] of controls.entries()) {
    expect(a.x + a.width, a.id).toBeLessThanOrEqual(header.x + header.width);
    expect(a.y + a.height, a.id).toBeLessThanOrEqual(warning.y);
    for (const b of controls.slice(index + 1)) {
      expect(a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height,
        `${a.id} overlaps ${b.id}`).toBe(false);
    }
  }
}

const WORKSPACE_40 = 'Agent Orchestrator Engineering Workspace';
const PROJECT_40 = 'Customer Reporting and Analytics Service';
const HEADER_GROUPS = [
  'studio-workspace-overview', 'studio-workspace-picker-trigger', 'studio-project-picker-trigger', 'studio-global-search-trigger',
  'studio-live-deploy', 'studio-attention-trigger', 'studio-titlebar-defaults', 'studio-titlebar-account',
];

/** AGT-5402: one 48 px row of six groups at every width from 1280 px, with 40-character names. */
test.describe('one-line header', () => {
  test.beforeEach(async ({ page }) => {
    const response = await page.request.get('/api/v1/projects');
    expect(response.ok()).toBe(true);
    const real = await response.json() as RegistryProjectSummary[];
    expect(real.length).toBeGreaterThan(0);
    const projects = real.map((project, index) => ({ ...project, workspaceId: 'ws-long',
      displayName: index === 0 ? PROJECT_40 : project.displayName }));
    await page.route(/\/api\/v1\/projects(?:\?|$)/, route => route.fulfill({ json: projects }));
    await page.route(/\/api\/v1\/workspaces(?:\?|$)/, route => route.fulfill({ json: [
      { id: 'ws-long', displayName: WORKSPACE_40, sortOrder: 0, isDefault: true, projects }] }));
    await page.route('**/api/system/version', route => route.fulfill({ json: {
      version: '0.9.5', commit: COMMIT, tag: 'v0.9.5', deployedAt: '2026-12-27T08:30:00Z' } }));
    const names = real.flatMap(project => [project.id, project.displayName, PROJECT_40]);
    await page.route('**/api/develop-states', route => route.fulfill({ json: names.map(project => ({
      project, developState: 'green', lastGreenSha: COMMIT, lineStop: null })) }));
    await page.goto('/#/overview');
    await page.getByTestId('studio-project-picker-trigger').click();
    await page.getByRole('menu', { name: 'Project picker' }).getByRole('menuitem', { name: new RegExp(PROJECT_40) }).click();
    await expect(page.getByTestId('studio-project-picker-trigger')).toContainText(PROJECT_40);
    await page.getByTestId('studio-project-picker-trigger').blur();
  });

  test('keeps six groups on one row at 1280, 1440 and 1920 px in both themes', async ({ page }, testInfo) => {
    test.setTimeout(120_000);
    const results = resolve(process.env['JOB_RESULTS_DIR'] ?? testInfo.outputDir, 'after');
    mkdirSync(results, { recursive: true });
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await expect(page.getByTestId('studio-titlebar-active-workspace')).toHaveText(WORKSPACE_40);
    await expect(page.getByRole('button', { name: 'All workspaces overview' })).toHaveAccessibleDescription(WORKSPACE_40);
    await expect(page.getByRole('button', { name: 'Switch workspace' })).toBeVisible();
    for (const width of [1280, 1440, 1920]) {
      await page.setViewportSize({ width, height: 800 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.mouse.move(width - 10, 790);
        await page.evaluate(() => document.fonts.ready);
        const header = (await page.getByTestId('studio-titlebar').boundingBox())!;
        expect(header.height, `header height at ${width}`).toBe(48);
        expect(await page.getByTestId('studio-titlebar').evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
        const boxes = [];
        for (const id of HEADER_GROUPS) {
          const control = page.getByTestId(id);
          await expect(control, id).toBeVisible();
          boxes.push({ id, ...(await control.boundingBox())! });
        }
        for (const [index, a] of boxes.entries()) {
          expect(a.x, a.id).toBeGreaterThanOrEqual(header.x);
          expect(a.x + a.width, a.id).toBeLessThanOrEqual(header.x + header.width);
          expect(a.y + a.height, a.id).toBeLessThanOrEqual(header.y + header.height);
          for (const b of boxes.slice(index + 1)) {
            expect(a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height,
              `${a.id} overlaps ${b.id} at ${width}`).toBe(false);
          }
        }
        // Order: place, search, live state, Needs you, default model, account.
        const order = [...boxes].sort((a, b) => a.x - b.x).map(box => box.id);
        expect(order).toEqual(HEADER_GROUPS);
        const place = (await page.locator('.studio-topbar__scope').boundingBox())!;
        expect(place.width, `place width at ${width}`).toBeLessThanOrEqual(header.width / 3 + 1);
        await expect(page.locator('.studio-topbar__search-label')).toBeVisible();
        const search = boxes.find(box => box.id === 'studio-global-search-trigger')!;
        expect(search.width).toBeLessThanOrEqual(420);
        await expect(page.getByTestId('studio-live-deploy')).toHaveText('Live 0.9.5');
        await expect(page.getByTestId('studio-attention-trigger')).toHaveText(/^\s*Needs you\s*\d+\s*$/);
        // A networked account shows its name from 1440 px; a local install has no account name.
        if (await page.locator('.account-control__name').count()) {
          await expect(page.locator('.account-control__name')).toBeVisible({ visible: width >= 1440 });
        }
        const projectLabel = (await page.getByTestId('studio-titlebar-project-name').boundingBox())!;
        expect(projectLabel.width, `project label at ${width}`).toBeGreaterThan(50);
        await page.screenshot({ path: resolve(results, `header-after-${width}-${theme}.png`), clip: { x: 0, y: 0, width, height: 140 } });
      }
    }
    await page.setViewportSize({ width: 1440, height: 800 });
    await page.getByTestId('studio-live-deploy').click();
    await expect(page.getByTestId('studio-live-panel')).toBeVisible();
    const panel = (await page.getByTestId('studio-live-panel').boundingBox())!;
    expect(panel.x).toBeGreaterThanOrEqual(0);
    expect(panel.x + panel.width).toBeLessThanOrEqual(1440);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: resolve(results, `header-live-panel-1440-${theme}.png`), clip: { x: 0, y: 0, width: 1440, height: 360 } });
    }
    await page.keyboard.press('Escape');
    await page.getByTestId('studio-titlebar-account').click();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: resolve(results, `header-account-menu-1440-${theme}.png`), clip: { x: 0, y: 0, width: 1440, height: 300 } });
    }
    await page.keyboard.press('Escape');
    expect(errors).toEqual([]);
  });

  test('reaches every former header function by mouse and keyboard', async ({ page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize({ width: 1280, height: 800 });

    // Place: both pickers open by keyboard and close back to their trigger.
    const workspace = page.getByTestId('studio-workspace-picker-trigger');
    await workspace.focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('menu', { name: 'Workspace picker' })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(workspace).toBeFocused();
    await page.getByTestId('studio-workspace-overview').hover();
    await expect(page.getByRole('tooltip').filter({ hasText: WORKSPACE_40 })).toBeVisible();
    await page.getByTestId('studio-project-picker-trigger').hover();
    await expect(page.getByRole('tooltip').filter({ hasText: PROJECT_40 })).toBeVisible();

    // Search: click and Ctrl K.
    await page.getByTestId('studio-global-search-trigger').click();
    await expect(page.getByTestId('global-search-input')).toBeFocused();
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('global-search-input')).toBeHidden();
    await expect(page.getByTestId('studio-global-search-trigger')).toBeFocused();

    // Live state: the panel shows version, commit and develop; Escape returns focus; Delivery opens.
    const live = page.getByTestId('studio-live-deploy');
    await live.focus();
    await expect(live).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('studio-live-version')).toHaveText('0.9.5');
    await expect(page.getByTestId('studio-live-commit')).toHaveText(COMMIT.slice(0, 12));
    await expect(page.getByTestId('board-develop-state')).toHaveText('Develop green');
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('studio-live-panel')).toHaveCount(0);
    await expect(live).toBeFocused();
    await live.click();
    await page.getByTestId('studio-live-open-delivery').click();
    await expect(page.getByTestId('studio-nav-delivery')).toHaveAttribute('aria-current', 'page');

    // Needs you opens Decisions; other decisions and notices sit in its Attention shortcuts panel.
    await page.getByTestId('studio-attention-trigger').press('Enter');
    await expect(page).toHaveURL(/#\/decisions$/);
    await page.getByRole('button', { name: 'Attention shortcuts' }).click();
    await expect(page.getByTestId('attention-list-summary')).toContainText('Notices');
    await expect(page.getByTestId('studio-attention-notice-count')).toHaveText(/^\d+$/);
    await page.keyboard.press('Escape');

    // The header opens the shared default agent picker in Workspace settings.
    await page.getByTestId('studio-titlebar-defaults').click();
    await page.getByTestId('workspace-default-agent').click();
    await expect(page.getByTestId('workspace-default-agent-picker')).toBeVisible();
    await page.keyboard.press('Escape');

    // Account: the theme (light, dark, system) is a menu entry, reachable by keyboard.
    const account = page.getByTestId('studio-titlebar-account');
    await account.focus();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('studio-account-menu-item-theme-light')).toBeFocused();
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter');
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', 'dark');
    await account.click();
    await expect(page.getByTestId('studio-account-menu-item-theme-dark')).toHaveAttribute('aria-current', 'true');
    await page.getByTestId('studio-account-menu-item-theme-light').click();
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', 'light');
    await account.click();
    await page.getByTestId('studio-account-menu-item-theme-system').click();
    // An effect stores the choice after the click.
    await expect.poll(() => page.evaluate(() => localStorage.getItem('atp.studio.theme'))).toBe('system');
  });
});

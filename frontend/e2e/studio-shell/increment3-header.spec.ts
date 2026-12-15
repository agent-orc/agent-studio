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
  const project = page.getByTestId('studio-project-picker-trigger');
  const projects = page.getByRole('menu', { name: 'Project picker' });
  const scopes = page.getByRole('menu', { name: 'Workspace picker' });

  // AGT-5115: without a stored choice the default is the workspace with the most running cards;
  // the renamed project leaves Engineering without cards here, so choose it explicitly.
  await expect(workspace).not.toContainText('All workspaces');
  await workspace.click();
  await scopes.getByRole('menuitem', { name: ENGINEERING }).click();
  await expect(workspace).toContainText(ENGINEERING);
  await project.click();
  await expect(projects.getByRole('menuitem')).toHaveCount(2);
  await expect(projects.getByRole('menuitem', { name: LONG_PROJECT + ' (DEMO)', exact: true })).toBeVisible();
  await expect(projects.getByRole('menuitem', { name: 'All projects', exact: true })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(project).toBeFocused();

  await workspace.press('Enter');
  await expect(scopes.getByRole('menuitem')).toHaveText([ENGINEERING, OPERATIONS, 'All workspaces']);
  await scopes.getByRole('menuitem', { name: OPERATIONS }).click();
  await expect(workspace).toContainText(OPERATIONS);
  await expect(page).toHaveURL(/#\/overview$/);
  await project.click();
  await expect(projects.getByRole('menuitem')).toHaveCount(2);
  await projects.getByRole('menuitem', { name: 'Demo Platform (PLAT)' }).click();
  await expect(page).toHaveURL(/#\/projects\/demo-platform\/board$/);
  await page.reload();
  await expect(workspace).toContainText(OPERATIONS);
  await expect(project).toContainText('Demo Platform (PLAT)');

  await workspace.click();
  await scopes.getByRole('menuitem', { name: ENGINEERING }).click();
  await expect(project).toContainText('All projects');
  await expect(workspace).toContainText(ENGINEERING);

  await page.getByTestId('studio-nav-decisions').click();
  await expect(page).toHaveURL(/#\/decisions$/);
  const sidebarUrl = page.url();
  await page.getByTestId('studio-nav-overview').click();
  await page.getByTestId('studio-attention-trigger').press('Enter');
  await expect(page).toHaveURL(sidebarUrl);
  await expect(page.getByTestId('decisions-area')).toHaveAttribute('data-view', 'needs');
  await expect(workspace).toContainText(ENGINEERING);

  const deploy = page.getByTestId('studio-live-deploy');
  await expect(deploy).toHaveText('Live 1.2.3 · abcdef012');
  await deploy.click();
  await expect(page.getByTestId('studio-nav-delivery')).toHaveAttribute('aria-current', 'page');
});

test('keeps the complete workspace name clear of the header tools and offline banner', async ({ page, context }, testInfo) => {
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
  await expect(page.getByTestId('studio-deploy-state')).toContainText('Develop green');

  const prototype = await context.newPage();
  await prototype.goto(pathToFileURL(PROTOTYPE).href + '#tasks');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.evaluate(() => document.fonts.ready);
    await checkLayout(page);
    const projectName = (await page.getByTestId('studio-titlebar-project-name').boundingBox())!;
    expect(projectName.width).toBeGreaterThan(70);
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

async function checkLayout(page: Page): Promise<void> {
  const titlebar = page.getByTestId('studio-titlebar');
  const banner = page.getByTestId('offline-banner');
  const header = (await titlebar.boundingBox())!;
  const warning = (await banner.boundingBox())!;
  expect(warning.y).toBeGreaterThanOrEqual(header.y + header.height);
  const crumb = page.getByTestId('studio-titlebar-active-workspace');
  expect(await crumb.evaluate(label => label.scrollWidth)).toBeLessThanOrEqual(await crumb.evaluate(label => label.clientWidth));
  const controls = await Promise.all([
    'studio-workspace-picker-trigger', 'studio-project-picker-trigger', 'studio-global-search-trigger',
    'studio-live-deploy', 'studio-deploy-state', 'studio-titlebar-theme', 'studio-attention-trigger',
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

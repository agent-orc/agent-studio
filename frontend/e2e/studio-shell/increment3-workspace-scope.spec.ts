import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import type { RegistryProjectSummary } from '../../src/app/models/task.model';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5115: the workspace chosen in the header scopes the views. The demo
 * stack's two projects are split into two workspaces; Overview, Taskboard,
 * Projects, Decisions and Development then show only the cards and projects
 * of the chosen workspace, and All workspaces shows both. The Overview is
 * captured at 1440x900 in both themes beside the prototype Overview.
 */
const APP = 'Demo App';
const PLATFORM = 'Demo Platform';
const APP_SPACE = 'Product Engineering';
const PLATFORM_SPACE = 'Platform Operations';
const PROTOTYPE = resolve(__dirname, '../../../docs/design/prototype-inc3/index.html');

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(180_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_E2E_PROFILE'] !== 'demo', 'Uses the two projects from the isolated demo stack.');
  const response = await page.request.get('/api/v1/projects');
  expect(response.ok()).toBe(true);
  const projects = (await response.json() as RegistryProjectSummary[]).map(project => ({
    ...project,
    workspaceId: project.displayName === APP ? 'ws-product' : 'ws-platform',
  }));
  const workspaces = [
    { id: 'ws-product', displayName: APP_SPACE, sortOrder: 0, isDefault: true },
    { id: 'ws-platform', displayName: PLATFORM_SPACE, sortOrder: 1, isDefault: false },
  ].map(workspace => ({ ...workspace, projects: projects.filter(project => project.workspaceId === workspace.id) }));
  await page.route(/\/api\/v1\/projects(?:\?|$)/, route => route.fulfill({ json: projects }));
  await page.route(/\/api\/v1\/workspaces(?:\?|$)/, route => route.fulfill({ json: workspaces }));
  await page.route('**/api/develop-states', route => route.fulfill({
    json: [
      { project: APP, developState: 'green', lastGreenSha: null },
      { project: PLATFORM, developState: 'red', lastGreenSha: null },
    ],
  }));
});

async function chooseWorkspace(page: Page, name: string): Promise<void> {
  const trigger = page.getByTestId('studio-workspace-picker-trigger');
  await trigger.click();
  await page.getByRole('menu', { name: 'Workspace picker' }).getByRole('menuitem', { name, exact: true }).click();
  await expect(page.getByTestId('studio-titlebar-active-workspace')).toHaveText(name);
}

async function openCards(page: Page): Promise<number> {
  const meta = await page.getByTestId('work-overview-meta').innerText();
  return Number(/(\d+) open cards/.exec(meta)?.[1]);
}

async function attributeValues(page: Page, testId: string, attribute: string): Promise<string[]> {
  return page.getByTestId(testId).evaluateAll((nodes, name) => nodes.map(node => node.getAttribute(name) ?? ''), attribute);
}

test('the header workspace scopes Overview, Taskboard, Projects, Decisions and Development', async ({ page }) => {
  await page.goto('/#/overview');
  await expect(page.getByTestId('work-overview')).toBeVisible({ timeout: 30_000 });
  // The default is a concrete workspace the user works in, not All workspaces.
  await expect(page.getByTestId('studio-titlebar-active-workspace')).not.toHaveText('All workspaces');

  await chooseWorkspace(page, PLATFORM_SPACE);
  await expect(page.getByTestId('work-overview-scope')).toHaveText(PLATFORM_SPACE);
  await expect.poll(() => attributeValues(page, 'work-project-row', 'data-project')).toEqual([PLATFORM]);
  for (const row of await page.getByTestId('work-overview-running-row').all()) await expect(row).not.toContainText(APP);
  const platformOpen = await openCards(page);

  await chooseWorkspace(page, APP_SPACE);
  await expect(page.getByTestId('work-overview-scope')).toHaveText(APP_SPACE);
  await expect.poll(() => attributeValues(page, 'work-project-row', 'data-project')).toEqual([APP]);
  for (const row of await page.getByTestId('work-overview-running-row').all()) await expect(row).not.toContainText(PLATFORM);
  const appOpen = await openCards(page);

  await chooseWorkspace(page, 'All workspaces');
  await expect(page.getByTestId('work-overview-scope')).toHaveText('All workspaces');
  await expect.poll(() => openCards(page)).toBe(platformOpen + appOpen);
  await expect.poll(async () => (await attributeValues(page, 'work-project-row', 'data-project')).sort()).toEqual([APP, PLATFORM]);

  // Taskboard: All projects of the chosen workspace only.
  await chooseWorkspace(page, PLATFORM_SPACE);
  await page.getByTestId('work-overview-open-board').click();
  await expect(page.getByTestId('board-open-sum')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('task-card').first()).toBeVisible({ timeout: 30_000 });
  expect(new Set(await attributeValues(page, 'task-card', 'data-project'))).toEqual(new Set([PLATFORM]));
  await chooseWorkspace(page, 'All workspaces');
  await expect.poll(async () => new Set(await attributeValues(page, 'task-card', 'data-project'))).toEqual(new Set([APP, PLATFORM]));

  // Projects: the portfolio lists the workspace's projects.
  await chooseWorkspace(page, APP_SPACE);
  await page.goto('/#/projects');
  await expect(page.getByTestId('work-projects')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('work-projects-meta')).toContainText(`in ${APP_SPACE}`);
  await expect.poll(() => attributeValues(page, 'work-project-row', 'data-project')).toEqual([APP]);

  // Decisions: the area opens with the same scope in the header.
  await page.goto('/#/decisions');
  await expect(page.getByTestId('decisions-area')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('studio-titlebar-active-workspace')).toHaveText(APP_SPACE);

  // Development: running cards and develop states of the workspace.
  await page.goto('/#/development');
  await expect(page.getByTestId('run-development')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('run-develop-row')).toHaveCount(1);
  await expect(page.getByTestId('run-develop-row')).toContainText(APP);
  for (const row of await page.getByTestId('run-running-row').all()) await expect(row).not.toContainText(PLATFORM);
  await chooseWorkspace(page, PLATFORM_SPACE);
  await expect(page.getByTestId('run-develop-row')).toHaveCount(1);
  await expect(page.getByTestId('run-develop-row')).toContainText(PLATFORM);

  // The choice survives a reload.
  await page.reload();
  await expect(page.getByTestId('studio-titlebar-active-workspace')).toHaveText(PLATFORM_SPACE);
});

test('captures the scoped Overview beside the prototype in both themes', async ({ page, context }, testInfo) => {
  const results = resolve(process.env['JOB_RESULTS_DIR'] ?? testInfo.outputDir, 'workspace-scope');
  mkdirSync(results, { recursive: true });
  await page.goto('/#/overview');
  await expect(page.getByTestId('work-overview')).toBeVisible({ timeout: 30_000 });
  await chooseWorkspace(page, PLATFORM_SPACE);
  const prototype = await context.newPage();
  await prototype.setViewportSize({ width: 1440, height: 900 });
  await prototype.goto(pathToFileURL(PROTOTYPE).href + '#overview');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.evaluate(() => document.fonts.ready);
    await page.mouse.move(10, 880);
    await page.screenshot({ path: resolve(results, `overview-${theme}.png`) });
    await page.getByTestId('studio-workspace-picker-trigger').click();
    await expect(page.getByRole('menu', { name: 'Workspace picker' })).toBeVisible();
    await page.screenshot({ path: resolve(results, `overview-workspace-picker-${theme}.png`) });
    await page.keyboard.press('Escape');
    await prototype.evaluate(value => document.documentElement.setAttribute('data-theme', value), theme);
    await prototype.screenshot({ path: resolve(results, `overview-prototype-${theme}.png`) });
  }
  await prototype.close();
});

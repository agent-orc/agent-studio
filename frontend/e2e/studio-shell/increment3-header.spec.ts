import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { RegistryWorkspaceListItem } from '../../src/app/models/task.model';
import { setThemeThroughControl } from '../helpers/theme';

const PROJECT = 'Demo App';
const OTHER_PROJECT = 'Demo Platform';
const WORKSPACE = 'Agent Orchestrator';
const LONG_WORKSPACE = 'MemoWikis Research and Platform Operations';
const LONG_PROJECT = 'Demo Platform Deployment and Infrastructure Operations';
const RELEASE_COMMIT = 'ae2e8dd92b012345678901234567890123456789';
const viewport = { width: 1440, height: 900 };

test.use({ viewport, reducedMotion: 'reduce' });

test.beforeEach(() => {
  test.skip(process.env.PW_PREBUILT !== '1' || process.env.PW_E2E_PROFILE !== 'demo',
    'Requires the isolated Playwright demo workspace.');
});

async function provideWorkspaces(page: Page): Promise<void> {
  const request = await page.request.get('/api/v1/workspaces');
  expect(request.ok()).toBe(true);
  const [workspace] = await request.json() as RegistryWorkspaceListItem[];
  const app = workspace.projects.find(project => project.displayName === PROJECT)!;
  const platform = workspace.projects.find(project => project.displayName === OTHER_PROJECT)!;
  const workspaces: RegistryWorkspaceListItem[] = [
    { ...workspace, displayName: WORKSPACE, projects: [app] },
    { ...workspace, id: 'ws-memos', displayName: LONG_WORKSPACE, isDefault: false,
      projects: [{ ...platform, displayName: LONG_PROJECT, workspaceId: 'ws-memos' }] },
    { ...workspace, id: 'ws-private', displayName: 'Privat', isDefault: false, projects: [] },
  ];
  await page.route(/\/api\/(v1\/)?workspaces(?:\?|$)/, route => route.fulfill({ json: workspaces }));
  await page.route(/\/api\/watch-paths(?:\?|$)/, async route => {
    const response = await route.fetch();
    const paths = await response.json() as { name: string; path: string }[];
    await route.fulfill({ response, json: paths.map(path => path.name === OTHER_PROJECT ? { ...path, name: LONG_PROJECT } : path) });
  });
}

function picker(page: Page) {
  return page.getByTestId('studio-project-picker-trigger');
}

function project(page: Page, name: string) {
  return page.getByTestId(`studio-project-picker-item-${name}`);
}

test('selects a workspace, scopes projects and follows a project link back to its workspace', async ({ page }) => {
  await provideWorkspaces(page);
  await page.goto('/#/board');
  const workspace = page.getByRole('combobox', { name: 'Workspace', exact: true });
  await expect(workspace.getByRole('option')).toHaveText(['All workspaces', WORKSPACE, LONG_WORKSPACE, 'Privat']);

  await workspace.selectOption({ label: WORKSPACE });
  await expect(picker(page)).toContainText('Choose project');
  await picker(page).press('Enter');
  await expect(project(page, PROJECT)).toContainText('Demo App (DEMO)');
  await expect(project(page, LONG_PROJECT)).toHaveCount(0);
  await project(page, PROJECT).click();
  await expect(page).toHaveURL(/#\/projects\/demo-app\/board$/);
  await expect(workspace).toHaveValue('ws-default');
  await expect(picker(page)).toContainText('(DEMO)');

  await workspace.selectOption({ label: LONG_WORKSPACE });
  await expect(page).toHaveURL(/#\/board$/);
  await expect(workspace).toHaveValue('ws-memos');
  await picker(page).click();
  await expect(project(page, PROJECT)).toHaveCount(0);
  await expect(project(page, LONG_PROJECT)).toContainText('(PLAT)');
  await project(page, LONG_PROJECT).click();
  await expect(page).toHaveURL(/#\/projects\/demo-platform-deployment-and-infrastructure-operations\/board$/);
  await page.reload();
  await expect(workspace).toHaveValue('ws-memos');

  await workspace.selectOption({ label: 'Privat' });
  await picker(page).click();
  await expect(page.getByRole('menu', { name: 'Project picker' }).getByRole('menuitem')).toHaveCount(1);
  await project(page, '__all__').click();
  await expect(workspace).toHaveValue('');
  await expect(picker(page)).toContainText('All projects');
  await picker(page).click();
  await expect(project(page, PROJECT)).toBeVisible();
  await expect(project(page, LONG_PROJECT)).toBeVisible();
});

test('opens the same Decisions route from the sidebar and Needs you', async ({ page }) => {
  await page.route('**/api/system/about', route => route.fulfill({
    json: { tag: 'untagged', commit: RELEASE_COMMIT, legacy: true },
  }));
  await page.goto('/#/board');
  await page.getByTestId('studio-nav-decisions').click();
  await expect(page).toHaveURL(/#\/decisions$/);
  await expect(page.getByRole('heading', { name: 'Needs decision', exact: true })).toBeVisible();
  await page.getByTestId('studio-view-tab-log').click();
  await expect(page).toHaveURL(/#\/decisions\/log$/);
  const needsYou = page.getByTestId('studio-attention-trigger');
  await needsYou.press('Enter');
  await expect(page).toHaveURL(/#\/decisions$/);
  await expect(page.getByTestId('studio-nav-decisions')).toHaveAttribute('aria-current', 'page');
  await expect(needsYou).toHaveAttribute('aria-current', 'page');
  await expect(page.getByRole('heading', { name: 'Needs decision', exact: true })).toBeVisible();
  await expect(page.getByTestId('studio-live-deploy')).toHaveCount(0);
});

test('keeps the workspace and header controls readable in both themes and opens Delivery from the live deploy', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await provideWorkspaces(page);
  await page.route('**/api/system/about', route => route.fulfill({
    json: { tag: 'v0.9.5', commit: RELEASE_COMMIT, legacy: false },
  }));
  await page.route('**/api/develop-states', route => route.fulfill({
    json: [{ project: LONG_PROJECT, developState: 'green', lastGreenSha: RELEASE_COMMIT, quarantinedCount: 0 },
      { project: PROJECT, developState: 'green', lastGreenSha: RELEASE_COMMIT, quarantinedCount: 0 }],
  }));
  await page.goto('/#/projects/demo-platform-deployment-and-infrastructure-operations/board');
  await expect(picker(page)).toContainText(LONG_PROJECT);
  const workspace = page.getByRole('combobox', { name: 'Workspace', exact: true });
  await expect(workspace).toHaveValue('ws-memos');
  const liveDeploy = page.getByTestId('studio-live-deploy');
  await expect(liveDeploy).toHaveText('Live v0.9.5 · ae2e8dd92');
  await expect(page.getByTestId('studio-deploy-state')).toContainText('Develop green');
  const header = page.getByTestId('studio-titlebar');
  await expect(header.getByTestId('studio-global-search-trigger')).toBeVisible();
  await expect(header.getByTestId('studio-titlebar-theme')).toBeVisible();
  await expect(header.getByTestId('studio-attention-trigger')).toBeVisible();

  const assertHeaderFits = async () => {
    expect(await workspace.evaluate((select: HTMLSelectElement) => {
      const context = document.createElement('canvas').getContext('2d')!;
      context.font = getComputedStyle(select).font;
      return select.clientWidth >= context.measureText(select.selectedOptions[0].text).width;
    })).toBe(true);
    expect(await header.evaluate(element => {
      const bounds = element.getBoundingClientRect();
      const controls = [...element.querySelectorAll('button, select')].map(control => control.getBoundingClientRect())
        .filter(rect => rect.width && rect.height);
      return controls.every((rect, index) => rect.left >= bounds.left - 1 && rect.right <= bounds.right + 1
        && rect.top >= bounds.top - 1 && rect.bottom <= bounds.bottom + 1
        && controls.slice(index + 1).every(other => rect.right <= other.left + 1 || other.right <= rect.left + 1
          || rect.bottom <= other.top + 1 || other.bottom <= rect.top + 1));
    })).toBe(true);
  };

  const shots = process.env.JOB_RESULTS_DIR;
  if (shots) mkdirSync(shots, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setThemeThroughControl(page, theme);
    await page.evaluate(() => document.fonts.ready);
    await assertHeaderFits();
    await page.setViewportSize({ width: 1024, height: viewport.height });
    await assertHeaderFits();
    await page.setViewportSize(viewport);
  }

  await workspace.selectOption({ label: WORKSPACE });
  await picker(page).click();
  await project(page, PROJECT).click();
  await expect(page).toHaveURL(/#\/projects\/demo-app\/board$/);
  await page.mouse.move(20, 52);
  for (const theme of ['light', 'dark'] as const) {
    await setThemeThroughControl(page, theme);
    await page.mouse.move(20, 52);
    await assertHeaderFits();
    if (shots) await page.screenshot({ path: join(shots, `header-studio-${theme}.png`) });
  }

  await liveDeploy.click();
  await expect(page).toHaveURL(/#\/delivery(?:\/environments)?$/);
  await expect(page.getByTestId('studio-nav-delivery')).toHaveAttribute('aria-current', 'page');
  expect(errors).toEqual([]);
});

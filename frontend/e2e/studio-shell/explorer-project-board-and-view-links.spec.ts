import { mkdirSync } from 'node:fs';
import * as path from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/dev-backend';
import { dismissDevErrorDialog, setTheme, type Theme } from '../helpers/theme';
import { openProjectDestination, openProjectPage, openProjectsPage, viewTitle } from '../helpers/studio-nav';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * ASS-658/ASS-597: a project's destinations (Board, Documents, Wiki, Deck,
 * Deploy, Operations) stay reachable. Since AGT-5388 the Projects page has
 * no workspace tree; a person opens the project page from the portfolio
 * table and reaches each destination from the sidebar (which scopes to the
 * open project), the project rail, or the overview buttons. A destination
 * opens as the one view and the sidebar marks its area.
 *
 * Runs against the live backend's project list; short-circuits when the
 * configured board has no projects.
 */

async function gotoStudio(page: Page): Promise<void> {
  await page.route('**/api/crash-recovery/pending', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({ pending: [] }),
  }));
  await page.route('**/api/v1/studio/auth/status', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({
      profile: 'local',
      bootstrapRequired: false,
      authenticated: true,
      user: null,
    }),
  }));
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await page.waitForLoadState('domcontentloaded');
  await expect(page.getByTestId('studio-sidebar')).toBeVisible({ timeout: 30_000 });
}

async function proxyBackend(page: Page, baseUrl: string): Promise<void> {
  await page.route('**/api/**', async route => {
    const url = new URL(route.request().url());
    const json = (body: unknown) => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify(body),
    });
    if (/^\/api\/cli\/[^/]+\/models$/.test(url.pathname)) {
      await json({ models: [], source: 'deck-icon-evidence' });
      return;
    }
    if (url.pathname === '/api/cli/quota') {
      await json({ at: new Date().toISOString(), ttlSeconds: 600, snapshots: [] });
      return;
    }
    if (url.pathname === '/api/cli/usage') {
      await json({ at: new Date().toISOString(), sessions: [] });
      return;
    }
    const response = await route.fetch({
      url: `${baseUrl}${url.pathname}${url.search}`,
      timeout: 30_000,
    });
    await route.fulfill({ response });
  });
  await stubMockedStudioSession(page);
}

/** The first project of the portfolio table, or null when the board has none. */
async function firstProjectName(page: Page): Promise<string | null> {
  const projects = await openProjectsPage(page);
  const open = projects.getByTestId('work-project-open').first();
  if (!await open.waitFor({ state: 'visible', timeout: 20_000 }).then(() => true).catch(() => false)) return null;
  const label = (await open.getAttribute('aria-label')) ?? '';
  return label.replace(/^Open project /, '');
}

const DECK_ICON_SCREENSHOTS = process.env['JOB_RESULTS_DIR']
  ? path.resolve(process.env['JOB_RESULTS_DIR'])
  : path.resolve(__dirname, '..', '..', 'playwright-screenshots', 'deck-icon');
const LEGACY_DECK_NAME = ['Project', 'Hub'].join(' ');

test.describe('Project page · project destinations', () => {
  test('Deck naming is visible on the opened project surface in both themes', async ({ page, devBackend }, testInfo) => {
    test.setTimeout(120_000);
    expect(devBackend.port).toBeGreaterThan(0);
    mkdirSync(DECK_ICON_SCREENSHOTS, { recursive: true });
    const clientResponse = await fetch(`${devBackend.baseUrl}/api/clients/register`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ displayName: `deck-icon-evidence-${Date.now().toString(36)}` }),
    });
    const clientText = await clientResponse.text();
    expect(clientResponse.ok, clientText).toBe(true);
    const client = JSON.parse(clientText) as { id: string };
    const mutationHeaders = {
      'content-type': 'application/json',
      'X-Client-Id': client.id,
    };
    const workspaceResponse = await fetch(`${devBackend.baseUrl}/api/workspaces`);
    const workspaces = await workspaceResponse.json() as { id: string }[];
    let createdWorkspaceId: string | null = null;
    if (workspaces.length === 0) {
      const createWorkspaceResponse = await fetch(`${devBackend.baseUrl}/api/workspaces`, {
        method: 'POST',
        headers: mutationHeaders,
        body: JSON.stringify({ displayName: 'Deck Icon Evidence' }),
      });
      const createWorkspaceText = await createWorkspaceResponse.text();
      expect(createWorkspaceResponse.ok, createWorkspaceText).toBe(true);
      const workspace = JSON.parse(createWorkspaceText) as { id: string };
      createdWorkspaceId = workspace.id;
      workspaces.push(workspace);
    }
    const uniqueSuffix = Date.now().toString(36);
    const projectName = `Deck Icon Evidence ${uniqueSuffix}`;
    const projectResponse = await fetch(`${devBackend.baseUrl}/api/projects`, {
      method: 'POST',
      headers: mutationHeaders,
      body: JSON.stringify({
        sourceType: 'local-folder',
        workspaceId: workspaces[0].id,
        displayName: projectName,
        shortCode: `DI${uniqueSuffix.slice(-4)}`.toUpperCase(),
        rootPath: devBackend.workspace,
        repositoryPath: devBackend.workspace,
      }),
    });
    const projectText = await projectResponse.text();
    expect(projectResponse.ok, projectText).toBe(true);
    const createdProject = JSON.parse(projectText) as { id: string };
    await proxyBackend(page, devBackend.baseUrl);

    try {
      for (const theme of ['light', 'dark'] satisfies Theme[]) {
        await gotoStudio(page);
        await setTheme(page, theme);
        await dismissDevErrorDialog(page);

        await openProjectPage(page, projectName);
        await expect(viewTitle(page)).toContainText('Deck');
        await expect(page.getByTestId('deck-sidebar-header')).toContainText('Deck');
        await expect(page.getByTestId('project-shell-title')).toContainText(projectName);
        await page.getByTestId('project-shell').hover({ position: { x: 400, y: 300 } });

        await expect(page.locator('body')).not.toContainText(LEGACY_DECK_NAME);
        await expect(page.locator(
          `[aria-label*="${LEGACY_DECK_NAME}"], [title*="${LEGACY_DECK_NAME}"]`,
        )).toHaveCount(0);

        const screenshotPath = path.join(
          DECK_ICON_SCREENSHOTS,
          `deck-in-context--real-${theme}.png`,
        );
        await page.screenshot({ path: screenshotPath, fullPage: true });
        await testInfo.attach(`Deck opened surface (${theme})`, {
          path: screenshotPath,
          contentType: 'image/png',
        });
      }
    } finally {
      await page.unrouteAll({ behavior: 'ignoreErrors' });
      await fetch(`${devBackend.baseUrl}/api/projects/${createdProject.id}`, {
        method: 'DELETE',
        headers: { 'X-Client-Id': client.id },
      });
      if (createdWorkspaceId) {
        await fetch(`${devBackend.baseUrl}/api/workspaces/${createdWorkspaceId}`, {
          method: 'DELETE',
          headers: { 'X-Client-Id': client.id },
        });
      }
    }
  });

  test('the open project page offers Board, Documents, Wiki, Deploy and Operations', async ({ page, devBackend }) => {
    expect(devBackend.port).toBeGreaterThan(0);
    await gotoStudio(page);
    const name = await firstProjectName(page);
    if (!name) {
      test.skip(true, 'No projects loaded - project destination contract skipped.');
      return;
    }
    await openProjectPage(page, name);

    // The sidebar scopes Taskboard and Documents to the open project.
    await expect(page.getByTestId('studio-nav-taskboard')).toBeVisible();
    await expect(page.getByTestId('studio-nav-documents')).toBeVisible();
    // The project rail carries the Wiki; the overview opens Deploy and Operations.
    await expect(page.getByTestId('project-shell-rail-wiki')).toBeVisible();
    await expect(page.getByTestId('project-overview-open-deployment')).toBeVisible();
    await expect(page.getByTestId('project-overview-open-operations')).toBeVisible();
  });

  test('Deploy and Operations open outside the Deck in both themes', async ({ page, devBackend }) => {
    expect(devBackend.port).toBeGreaterThan(0);
    await gotoStudio(page);
    const name = await firstProjectName(page);
    if (!name) {
      test.skip(true, 'No projects loaded.');
      return;
    }
    const results = process.env.JOB_RESULTS_DIR;
    if (results) mkdirSync(results, { recursive: true });
    // Row tints fade over 120 ms; captures must show the settled active row.
    await page.addStyleTag({ content: '*, *::before, *::after { transition: none !important; }' });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await openProjectDestination(page, name, 'deploy');
      await expect(page.getByTestId('studio-nav-delivery')).toHaveAttribute('aria-current', 'page');
      await expect(page.getByTestId('project-deploy-area')).toBeVisible();
      await expect(page.getByTestId('deploy-tab-steps')).toBeVisible();
      await expect(page.getByText('Loading environments…')).toHaveCount(0);
      // Deploy is a project main item, not a Deck rail.
      await expect(page.getByTestId('project-shell')).toHaveCount(0);
      if (results) await page.screenshot({ path: path.join(results, `project-deploy-${theme}.png`), animations: 'disabled' });
      await openProjectDestination(page, name, 'operations');
      await expect(page.getByTestId('studio-nav-operations')).toHaveAttribute('aria-current', 'page');
      await expect(page.getByTestId('project-operations-area')).toBeVisible();
      await expect(page.getByTestId('project-operations-environments')).toBeVisible();
      await expect(page.getByText('Loading environments…')).toHaveCount(0);
      await expect(page.getByTestId('project-product-runtime-panel')).toBeVisible();
      if (results) await page.screenshot({ path: path.join(results, `project-operations-${theme}.png`), animations: 'disabled' });
    }
  });

  test('Taskboard opens the project kanban', async ({ page, devBackend }) => {
    expect(devBackend.port).toBeGreaterThan(0);
    await gotoStudio(page);
    const name = await firstProjectName(page);
    if (!name) {
      test.skip(true, 'No projects loaded - Board contract skipped.');
      return;
    }
    await openProjectDestination(page, name, 'board');
    await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page', { timeout: 5_000 });
    await expect(viewTitle(page)).toContainText('Taskboard');

    await expect(page.getByTestId('studio-project-picker-trigger')).toContainText(name);
    await expect(page.getByTestId('studio-titlebar-workspace')).toHaveCount(0);
    await expect(page.getByTestId('studio-titlebar-active-tab')).toHaveCount(0);
    await expect(page.getByTestId('studio-titlebar')).not.toContainText('Board');
  });

  test('the project page opens the Deck', async ({ page, devBackend }) => {
    expect(devBackend.port).toBeGreaterThan(0);
    await gotoStudio(page);
    const name = await firstProjectName(page);
    if (!name) {
      test.skip(true, 'No projects loaded - Deck contract skipped.');
      return;
    }
    await openProjectPage(page, name);
    await expect(viewTitle(page)).toContainText('Deck', { timeout: 5_000 });
    // Deploy and Operations are project main items; agent work stays in the Deck.
    await expect(page.getByTestId('project-shell-rail-overview')).toBeVisible();
    for (const key of ['deploy', 'operations', 'pipeline', 'observability']) {
      await expect(page.getByTestId(`project-shell-rail-${key}`)).toHaveCount(0);
    }
    await expect(page.getByTestId('project-shell-rail-agent-activity')).toBeVisible();
  });
});

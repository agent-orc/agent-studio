import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import type { GroupedJobsResponse, RegistryProjectSummary, TaskInfo } from '../../src/app/models/task.model';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5561: `#/workspaces` shows every workspace as a tile. The registry, the
 * board and the goals are fixtures with four workspaces, so the page is
 * captured at 1440 px and 390 px with the size of a real installation.
 */
const WORKSPACES = [
  { id: 'ws-studio', name: 'Agent Orchestrator', projects: [
    ['Agent Studio', 'AGT', 4], ['Task Server', 'TSK', 2], ['Coding Agent Chat', 'CAC', 1], ['Quality Studio', 'QST', 0], ['Runner Host', 'RUN', 0],
    ['Release Tools', 'REL', 0], ['Benchmark Suite', 'BEN', 0], ['Design System', 'DSY', 0], ['Operations Handbook', 'OPS', 0],
    ['Prompt Library', 'PRM', 0], ['Token Ledger', 'TOK', 0], ['Website', 'WEB', 0]] },
  { id: 'ws-memo', name: 'MemoWikis', projects: [['MemoWikis App', 'MEM', 1], ['MemoWikis Mobile', 'MOB', 0], ['Learning Content', 'LRN', 0]] },
  { id: 'ws-private', name: 'Privat', projects: [['Household', 'HOM', 0], ['Photo Archive', 'PHO', 0], ['Travel Planner', 'TRV', 0], ['Garden', 'GAR', 0]] },
  { id: 'ws-school', name: 'Schule im Aufbruch', projects: [['Learning Platform', 'SIA', 0]] },
] as const;

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(120_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_E2E_PROFILE'] !== 'demo', 'Takes its card and project shapes from the isolated demo stack.');
  const template = (await (await page.request.get('/api/v1/projects')).json() as RegistryProjectSummary[])[0];
  const board = await (await page.request.get('/api/v1/studio/board?includeLegacyReviewLane=false')).json() as GroupedJobsResponse;
  const sample = Object.values(board).flat().find((card): card is TaskInfo => !!card && typeof card === 'object' && 'projectName' in card)!;

  const workspaces = WORKSPACES.map((workspace, index) => ({
    id: workspace.id, displayName: workspace.name, sortOrder: index, isDefault: index === 0, color: null, createdAt: '2026-01-01T00:00:00Z',
    projects: workspace.projects.map(([displayName, shortCode]) => ({
      ...template, id: `PROJ-${shortCode}`, displayName, shortCode, workspaceId: workspace.id, archived: false,
      storageLocation: `/fixtures/${shortCode}`,
    })),
  }));
  let serial = 0;
  const cards = (projectName: string, state: string, count: number, extra: Partial<TaskInfo> = {}) => Array.from({ length: count }, () => {
    serial += 1;
    const at = new Date(Date.now() - serial * 3_600_000).toISOString();
    return { ...sample, id: `fixture-${serial}`, key: `FIX-${serial}`, taskKey: '', title: `Fixture card ${serial}`, projectName, state,
      enteredLaneAt: at, lastActivity: at, ...extra };
  });
  const decision = { kind: 'decision', decision: { status: 'pending', question: 'Which option?', options: [], decider: 'owner' } } as unknown as Partial<TaskInfo>;
  const lanes = {
    backlog: cards('Household', '0-backlog', 3), orchestratorPrep: [], ready: cards('Agent Studio', '2-ready', 5), failedPickup: [], codeNotComplete: [],
    preparation: [...cards('Agent Studio', '1-preparation', 2, decision), ...cards('MemoWikis App', '1-preparation', 1, decision)],
    progress: WORKSPACES.flatMap(workspace => workspace.projects.flatMap(([name, , running]) => cards(name, '3-progress', running))),
    autoReview: [], escalated: cards('Task Server', '5e-escalated', 1), completed: cards('Agent Studio', '6-completed', 9), archive: [],
    humanReview: [...cards('Agent Studio', '5-human-review', 3), ...cards('Learning Platform', '5-human-review', 1)],
  };
  await page.route(/\/api\/v1\/projects(?:\?|$)/, route => route.fulfill({ json: workspaces.flatMap(workspace => workspace.projects) }));
  await page.route(/\/api\/v1\/workspaces(?:\?|$)/, route => route.fulfill({ json: workspaces }));
  await page.route(/\/api\/v1\/studio\/board(?:\?|$)/, route => route.fulfill({ json: { ...lanes, gitStateAt: null, stale: false } }));
  await page.route(/\/api\/projects\/PROJ-[A-Z]+\/goals$/, route => {
    const project = /PROJ-([A-Z]+)/.exec(route.request().url())![1];
    if (project === 'GAR') return route.fulfill({ status: 503, json: { error: 'Goals are not readable' } });
    const items = project === 'AGT' ? [{ key: 'AGT-G1', state: 'active', problemCount: 2 }, { key: 'AGT-G2', state: 'active', problemCount: 0 }]
      : project === 'MEM' ? [{ key: 'MEM-G1', state: 'active', problemCount: 0 }] : [];
    return route.fulfill({ json: { projectName: project, folder: '', count: items.length, items, invalid: [] } });
  });
});

test('opens from the header, shows four workspaces and leads into one of them', async ({ page }, testInfo) => {
  const results = resolve(process.env['JOB_RESULTS_DIR'] ?? testInfo.outputDir, 'workspaces-page');
  mkdirSync(results, { recursive: true });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));

  await page.goto('/#/overview');
  await page.getByRole('button', { name: 'All workspaces overview' }).click();
  await expect(page).toHaveURL(/#\/workspaces$/);
  await expect(page.getByTestId('studio-view-title')).toHaveText('Workspaces');
  const studio = page.locator('[data-workspace="ws-studio"]');
  await expect(page.getByTestId('work-workspace-tile')).toHaveCount(4);
  await expect(studio.getByTestId('work-workspace-running')).toHaveText('7');
  await expect(studio).toContainText('Current');
  await expect(studio.getByTestId('work-workspace-goals')).toContainText('1 with a problem');
  await expect(page.locator('[data-workspace="ws-private"]')).toContainText('Goals not available');
  await expect(page.getByTestId('work-workspace-goals-pending')).toHaveCount(0);

  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.evaluate(() => document.fonts.ready);
      await page.mouse.move(2, 400);
      // The view scrolls inside the shell, so both can overflow.
      for (const box of ['html', '[data-testid="studio-main"]', '[data-testid="work-workspaces"]']) {
        expect(await page.locator(box).evaluate(node => node.scrollWidth - node.clientWidth), `${box} at ${width}`).toBeLessThanOrEqual(0);
      }
      await page.screenshot({ path: resolve(results, `workspaces-${width}-${theme}.png`) });
      // The whole page: a viewport as tall as the scrolled content.
      if (width === 390) {
        await page.setViewportSize({ width, height: 2100 });
        await page.screenshot({ path: resolve(results, `workspaces-${width}-${theme}-full.png`) });
        await page.setViewportSize({ width, height: 844 });
      }
    }
  }

  // The compact header hides the workspace name; its navigation lists the page.
  await page.getByTestId('work-workspace-open').filter({ hasText: 'MemoWikis' }).click();
  await expect(page).toHaveURL(/#\/overview$/);
  await page.getByTestId('studio-nav-menu').click();
  await expect(page.getByTestId('studio-nav-workspaces')).toBeVisible();
  await page.screenshot({ path: resolve(results, 'navigation-390-dark.png') });
  await page.getByTestId('studio-nav-workspaces').click();
  await expect(page).toHaveURL(/#\/workspaces$/);
  await expect(page.locator('[data-workspace="ws-memo"]')).toContainText('Current');

  await page.setViewportSize({ width: 1440, height: 900 });
  await setTheme(page, 'light');
  await page.getByRole('button', { name: 'Switch workspace' }).click();
  const menu = page.getByRole('menu', { name: 'Workspace picker' });
  await expect(menu.getByRole('menuitem').last()).toHaveText('Overview of all workspaces');
  await page.screenshot({ path: resolve(results, 'workspace-menu-1440-light.png') });
  await page.keyboard.press('Escape');

  await studio.getByTestId('work-workspace-decisions').click();
  await expect(page.getByTestId('decisions-area')).toHaveAttribute('data-view', 'needs');
  await expect(page.getByTestId('studio-titlebar-active-workspace')).toHaveText('Agent Orchestrator');

  // The address the card names opens the same view.
  await page.goto('/#/decisions/needs');
  await expect(page.getByTestId('decisions-area')).toHaveAttribute('data-view', 'needs');
  await page.goto('/#/workspaces');
  await page.locator('[data-project="MemoWikis App"]').click();
  await expect(page).toHaveURL(/#\/projects\/PROJ-MEM$/);
  await expect(page.getByTestId('studio-titlebar-active-workspace')).toHaveText('MemoWikis');
  expect(errors).toEqual([]);
});

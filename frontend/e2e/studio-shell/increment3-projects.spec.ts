import { expect, test, type Page } from '@playwright/test';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import type { GroupedJobs, RegistryWorkspaceListItem } from '../../src/app/models/task.model';
import { setTheme } from '../helpers/theme';

const PROJECT = 'Demo App';
const EXTRA_PROJECTS = ['Build Tools', 'Release Services', 'Product Docs', 'Quality Lab'];
const SECOND_WORKSPACE = 'Research Workspace';

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce' });

test.beforeEach(() => {
  test.skip(process.env['PW_E2E_PROFILE'] !== 'demo', 'Uses the isolated demo workspace.');
});

async function addPortfolioFixtures(page: Page): Promise<void> {
  await page.route('**/api/v1/workspaces**', async route => {
    const response = await route.fetch();
    const [workspace, ...others] = await response.json() as RegistryWorkspaceListItem[];
    const projects = EXTRA_PROJECTS.map((displayName, index) => ({
      ...workspace.projects[0], id: `PROJ-${90 + index}`, displayName, shortCode: `PX${index + 1}`,
      storageLocation: `/portfolio-test/${index}`, sortOrder: workspace.projects.length + index,
    }));
    const research = { ...workspace, id: 'ws-research', displayName: SECOND_WORKSPACE, isDefault: false,
      projects: [{ ...projects[0], id: 'PROJ-095', workspaceId: 'ws-research', displayName: 'Research Tools', shortCode: 'RT',
        storageLocation: '/portfolio-test/research' }] };
    await route.fulfill({ json: [{ ...workspace, projects: [...workspace.projects, ...projects] }, research, ...others] });
  });
  await page.route('**/api/v1/studio/board**', async route => {
    const response = await route.fetch();
    const board = await response.json() as GroupedJobs;
    const source = board.preparation.find(card => card.projectName === PROJECT)!;
    const decision = { ...source, id: 'portfolio-decision', taskKey: `${PROJECT}::portfolio-decision`,
      key: 'DEMO-990', title: 'Choose a release policy', kind: 'decision', decision: {
        status: 'pending', question: 'Which release policy?', options: [],
      } };
    await route.fulfill({ json: { ...board, preparation: [...board.preparation, decision] } });
  });
  await page.route('**/api/projects/*/token-usage/summary', async route => {
    const project = decodeURIComponent(new URL(route.request().url()).pathname.split('/')[3]);
    const usage = project === PROJECT ? { last7dTotalTokens: 312450, last7dCalls: 9 }
      : project === 'Demo Platform' ? { last7dTotalTokens: 18950, last7dCalls: 2 } : null;
    await route.fulfill({ json: { project, hasData: usage !== null, ...usage } });
  });
  await page.route('**/api/projects/*/environments', async route => {
    const project = decodeURIComponent(new URL(route.request().url()).pathname.split('/')[3]);
    const environments = project === PROJECT
      ? [{ declaration: { id: 'stage' }, health: 'healthy' }, { declaration: { id: 'production' }, health: 'crash-loop' }]
      : project === 'Demo Platform' ? [{ declaration: { id: 'production' }, health: 'healthy' }] : [];
    await route.fulfill({ json: { project, environments, promotions: [], failureCards: [] } });
  });
}

test('reads portfolio metrics, expands workspace projects, filters by prefix and opens the taskboard', async ({ page }) => {
  await addPortfolioFixtures(page);
  await page.goto('/#/projects');

  const projects = page.getByTestId('work-projects');
  const portfolio = projects.getByRole('table', { name: /Project portfolio directory/ });
  await expect(portfolio.getByRole('columnheader')).toHaveText([
    'Project', 'Completed (5d)', 'Open', 'Decisions Pending cards', 'Tokens (7d)', 'Operations', 'Human attention',
  ]);
  await expect(portfolio.getByRole('rowgroup').filter({ hasText: SECOND_WORKSPACE })).toContainText('Research Tools');
  const app = portfolio.getByTestId('work-project-row').filter({
    has: page.getByRole('button', { name: 'Open project Demo App', exact: true }),
  });
  await expect(app.getByRole('cell').nth(2)).toHaveText('1');
  await expect(app.getByRole('cell').nth(3)).toContainText('312,450');
  await expect(app.getByRole('cell').nth(3)).toContainText('9 calls');
  await expect(app.getByRole('cell').nth(4)).toHaveText('1 environment needs attention');
  await expect(app.getByRole('cell').nth(5)).toContainText('2 escalated');
  await expect(app.getByRole('cell').nth(5)).toContainText('4 review');

  const further = portfolio.getByRole('button', { name: '1 further workspace project' });
  const hidden = portfolio.getByRole('button', { name: 'Open project Quality Lab' });
  await expect(further).toHaveAttribute('aria-expanded', 'false');
  await expect(hidden).toHaveCount(0);
  await further.focus();
  await further.press('Enter');
  await expect(further).toHaveAttribute('aria-expanded', 'true');
  await expect(hidden).toBeVisible();
  await further.click();

  const filter = projects.getByRole('searchbox', { name: 'Filter projects' });
  await filter.fill('px4');
  await expect(portfolio).toHaveAccessibleName('Project portfolio directory (1 of 7)');
  await expect(hidden).toContainText('PX4');
  await expect(portfolio.getByTestId('work-project-row')).toHaveCount(1);
  await expect(portfolio.getByTestId('work-project-total-open')).toHaveText('0');
  await filter.fill('no matching prefix');
  await expect(portfolio).toContainText('No matching projects.');
  await filter.clear();

  await projects.getByRole('button', { name: 'Open taskboard (18)', exact: true }).click();
  await expect(page.getByTestId('studio-board')).toBeVisible();
});

test('captures Projects beside the prototype', async ({ page, context }, testInfo) => {
  await addPortfolioFixtures(page);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const results = process.env['JOB_RESULTS_DIR'] ?? testInfo.outputPath();
  const prototype = await context.newPage();
  const prototypePath = resolve(__dirname, '../../../docs/design/prototype-inc3/index.html');
  await prototype.goto(pathToFileURL(prototypePath).href + '#projects');
  await expect(prototype.getByRole('heading', { name: /Project portfolio directory/ })).toBeVisible();
  await page.goto('/#/projects');
  const portfolio = page.getByRole('table', { name: /Project portfolio directory/ });
  await expect(portfolio).toContainText('1 environment needs attention');
  await expect(portfolio.getByText('Loading…')).toHaveCount(0);
  await expect(portfolio.getByRole('button', { name: '1 further workspace project' })).toBeVisible();
  expect(await portfolio.evaluate(table => table.scrollWidth <= table.parentElement!.clientWidth)).toBe(true);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await prototype.evaluate(value => document.documentElement.dataset['theme'] = value, theme);
    await page.evaluate(() => document.fonts.ready);
    await prototype.evaluate(() => document.fonts.ready);
    await prototype.screenshot({ path: resolve(results, `projects-prototype-${theme}.png`) });
    await page.screenshot({ path: resolve(results, `projects-${theme}.png`) });
  }
  expect(errors).toEqual([]);
});

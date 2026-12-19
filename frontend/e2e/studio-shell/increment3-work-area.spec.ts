import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5020: the Work area from prototype Increment 3 on the isolated demo
 * stack (`npm run e2e` selects the demo profile for this file): Overview
 * across all projects, the Taskboard in Plan / Run / Decide with the Board and
 * List switch, the Projects list and one Decisions area with a tab per hash
 * route. Every total the views show is checked against the parts it names
 * (R3), and the views are captured in both themes at 1440 and 390 px beside
 * the matching prototype view from docs/design.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5020'), 'increment3-work-area');
const PROTOTYPE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'prototype-inc3', 'index.html');

const VIEWS = [
  { name: 'overview', hash: '#/overview', prototype: '#overview', ready: 'work-overview' },
  { name: 'taskboard', hash: '#/board', prototype: '#tasks', ready: 'board-open-sum' },
  { name: 'projects', hash: '#/projects', prototype: '#projects', ready: 'work-projects' },
  { name: 'decisions-needs', hash: '#/decisions', prototype: '#decisions', ready: 'decisions-area' },
  { name: 'decisions-log', hash: '#/decisions/log', prototype: '#decisions/log', ready: 'decisions-area' },
  { name: 'decisions-changes', hash: '#/decisions/changes', prototype: '#decisions/changes', ready: 'decisions-area' },
  { name: 'decisions-activity', hash: '#/decisions/activity', prototype: '#decisions/activity', ready: 'decision-activity' },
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
});

async function open(page: Page, hash: string, ready: string): Promise<void> {
  await page.goto(`/${hash}`);
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId(ready)).toBeVisible({ timeout: 30_000 });
}

async function settle(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  await page.waitForTimeout(400);
}

/** "Plan 4 + Run 2 + Decide 3 = 9" or "9 open = Plan 4 + Run 2 + Decide 3" -> parts and total. */
function parseSum(text: string): { parts: number[]; total: number } {
  const open = /^(\d+) open = (.*)$/.exec(text.trim());
  if (open) return { total: Number(open[1]), parts: [...open[2].matchAll(/(\d+)/g)].map(match => Number(match[1])) };
  const [left, right] = text.split('=');
  return { parts: [...left.matchAll(/(\d+)/g)].map(match => Number(match[1])), total: Number(right.trim().split(/\s/)[0]) };
}

async function numbers(locator: Locator): Promise<number[]> {
  return (await locator.allTextContents()).map(value => Number(value.trim()));
}

const total = (values: readonly number[]) => values.reduce((sum, value) => sum + value, 0);

test('Overview, Taskboard and Projects show the same open cards, and every total is the sum of its parts', async ({ page }) => {
  await open(page, '#/board', 'board-open-sum');
  await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page');
  const board = parseSum(await page.getByTestId('board-open-sum').innerText());
  expect(board.parts).toHaveLength(3);
  expect(total(board.parts)).toBe(board.total);
  for (const id of ['backlog', 'active', 'decide', 'done']) {
    const head = page.getByTestId(`board-group-sum-${id}`);
    await expect(head).toBeVisible();
    const text = await head.innerText();
    if (text.includes('=')) {
      const group = parseSum(text);
      expect(total(group.parts), `${id} head`).toBe(group.total);
    }
  }
  await expect(page.getByTestId('lane-group-backlog')).toContainText('Plan');
  await expect(page.getByTestId('lane-group-active')).toContainText('Run');
  await expect(page.getByTestId('lane-group-decide')).toContainText('Decide');

  // Board and List switch: the list holds exactly the open cards of the board.
  await page.getByTestId('board-view-list').click();
  await expect(page.getByTestId('board-task-list')).toBeVisible();
  await expect(page.getByTestId('board-task-list-row')).toHaveCount(board.total);
  await page.getByTestId('board-view-board').click();
  await expect(page.getByTestId('studio-board')).toBeVisible();

  await open(page, '#/overview', 'work-overview');
  await expect(page.getByTestId('studio-nav-overview')).toHaveAttribute('aria-current', 'page');
  const overview = parseSum(await page.getByTestId('work-overview-open-sum').innerText());
  expect(overview.total).toBe(board.total);
  expect(overview.parts.slice(0, 3)).toEqual(board.parts);
  expect(total(await numbers(page.getByTestId('work-sum-legend-count')))).toBe(overview.total);
  const overviewRows = await numbers(page.getByTestId('work-project-open-count'));
  expect(total(overviewRows)).toBe(Number(await page.getByTestId('work-project-total-open').innerText()));
  expect(Number(await page.getByTestId('work-project-total-open').innerText())).toBe(overview.total);
  for (const group of ['plan', 'run', 'decide']) {
    const cells = await numbers(page.locator(`[data-testid="work-project-group"][data-group="${group}"]`));
    const footer = Number(await page.locator(`[data-testid="work-project-total-group"][data-group="${group}"]`).innerText());
    expect(total(cells), group).toBe(footer);
  }
  const running = parseSum(await page.getByTestId('work-overview-running-sum').innerText());
  expect(total(running.parts)).toBe(running.total);
  await expect(page.getByTestId('work-overview-running-row')).toHaveCount(running.total);
  const days = await numbers(page.getByTestId('work-overview-day-count'));
  await expect(page.getByTestId('work-overview-completed-sum')).toContainText(`sum ${total(days)}`);

  await open(page, '#/projects', 'work-projects');
  await expect(page.getByTestId('studio-nav-projects')).toHaveAttribute('aria-current', 'page');
  const projectRows = await numbers(page.getByTestId('work-projects').getByTestId('work-project-open-count'));
  const projectTotal = Number(await page.getByTestId('work-projects').getByTestId('work-project-total-open').innerText());
  expect(total(projectRows)).toBe(projectTotal);
  expect(projectTotal).toBe(board.total);
  await page.getByTestId('work-project-lanes-toggle').click();
  const laneTotals = page.getByTestId('work-projects').getByTestId('work-project-total-lane');
  await expect(laneTotals.first()).toBeVisible();
  expect(total(await numbers(laneTotals))).toBe(projectTotal);
  await page.getByTestId('work-project-lanes-toggle').click();
  // The directory with its commands stays below the list.
  await expect(page.getByTestId('studio-projects')).toBeVisible();

  // A row opens the existing project hub.
  await page.getByTestId('work-projects').getByTestId('work-project-open').first().click();
  await expect.poll(() => new URL(page.url()).hash).toMatch(/^#\/projects\/[^/]+$/);
  await expect(page.getByTestId('studio-view-title')).toContainText('Deck');
});

test('Decisions has one hash route per tab and the old routes still open their content', async ({ page }) => {
  await open(page, '#/board', 'board-open-sum');
  await page.getByTestId('studio-nav-decisions').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/decisions');
  await expect(page.getByTestId('decisions-area')).toHaveAttribute('data-view', 'needs');
  await expect(page.getByRole('heading', { name: 'Decisions', exact: true })).toBeVisible();
  const lanes = parseSum(await page.getByTestId('decisions-lane-sum').innerText());
  expect(total(lanes.parts)).toBe(lanes.total);

  const tabs = [
    { id: 'log', hash: '#/decisions/log', heading: 'Decisions', level: 1 },
    { id: 'changes', hash: '#/decisions/changes', heading: 'Decisions', level: 1 },
    { id: 'activity', hash: '#/decisions/activity', heading: 'Decision activity', level: 2 },
    { id: 'needs', hash: '#/decisions', heading: 'Decisions', level: 1 },
  ] as const;
  for (const tab of tabs) {
    await page.getByTestId(`studio-view-tab-${tab.id}`).click();
    await expect.poll(() => new URL(page.url()).hash).toBe(tab.hash);
    await expect(page.getByTestId('decisions-area')).toHaveAttribute('data-view', tab.id);
    await expect(page.getByRole('heading', { name: tab.heading, level: tab.level, exact: true })).toBeVisible();
    await expect(page.getByTestId('studio-nav-decisions')).toHaveAttribute('aria-current', 'page');
  }

  // Each tab route opens directly, also after a reload.
  await open(page, '#/decisions/activity', 'decision-activity');
  for (const table of ['decision-activity-by-kind', 'decision-activity-by-actor']) {
    const panel = page.getByTestId(table);
    await expect(panel).toBeVisible();
    const rows = await numbers(panel.getByTestId('decision-activity-count'));
    expect(total(rows), table).toBe(Number(await panel.getByTestId('decision-activity-total').innerText()));
  }
  await open(page, '#/decisions/changes', 'decisions-area');
  await expect(page.getByTestId('decision-changes')).toBeVisible();

  // The old routes keep their content: the shared Decisions queue and a decision record.
  await open(page, '#/decision-desk', 'studio-view-title');
  await expect(page.getByRole('heading', { name: 'Decisions', exact: true })).toBeVisible();
  await expect(page.getByTestId('decisions-area')).toHaveAttribute('data-view', 'needs');
  await expect(page.getByTestId('studio-nav-decisions')).toHaveAttribute('aria-current', 'page');
  await open(page, '#/decisions/DEC-AGT-1', 'studio-view-title');
  await expect(page.getByTestId('studio-view-title')).toContainText('DEC-AGT-1');
  await expect(page.getByTestId('studio-nav-decisions')).toHaveAttribute('aria-current', 'page');
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the Work views in ${theme} at ${width} px beside the prototype`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      await open(page, '#/board', 'board-open-sum');
      await setTheme(page, theme);

      for (const view of VIEWS) {
        await open(page, view.hash, view.ready);
        await settle(page);
        if (view.name === 'decisions-needs') {
          const label = page.getByTestId('studio-view-tab-needs').getByText('Needs decision', { exact: true });
          await expect(label).toBeVisible();
          expect(await label.evaluate(node => node.scrollWidth - node.clientWidth)).toBeLessThanOrEqual(1);
        }
        await page.screenshot({ path: resolve(RESULTS, `${view.name}-${theme}-${width}.png`), fullPage: width === 1440 });
      }
      await open(page, '#/board', 'board-open-sum');
      await page.getByTestId('board-view-list').click();
      await expect(page.getByTestId('board-task-list')).toBeVisible();
      await settle(page);
      await page.screenshot({ path: resolve(RESULTS, `taskboard-list-${theme}-${width}.png`) });
      await page.getByTestId('board-view-board').click();

      const prototype = await page.context().newPage();
      await prototype.setViewportSize({ width, height });
      for (const view of VIEWS) {
        await prototype.goto(`${pathToFileURL(PROTOTYPE).href}${view.prototype}`);
        await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
        await prototype.waitForTimeout(300);
        await prototype.screenshot({ path: resolve(RESULTS, `prototype-${view.name}-${theme}-${width}.png`), fullPage: width === 1440 });
      }
      await prototype.close();
    });
  }
}

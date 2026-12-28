import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5531: the board shows one notice about missing server checkouts, with
 * one line for each project of the chosen workspace.
 */
const results = join(process.env['JOB_RESULTS_DIR'] ?? 'test-results', 'server-checkout-board-notice');

function project(id: string, displayName: string, workspaceId: string, repository: string) {
  return {
    id, displayName, shortCode: displayName.slice(0, 3).toUpperCase(), workspaceId, color: null, cliDefault: null,
    modelDefault: null, sortOrder: 0, storageLocation: `/store/projects/${id}/tasks`, repositoryPath: null, rootPath: null,
    repositoryUrl: `https://github.com/example/${repository}.git`, sourceType: 'local-folder', urls: [],
    archived: false, createdAt: '2026-01-01T00:00:00Z', // fixed-date: registry fixture
  };
}
type Project = ReturnType<typeof project>;

const WIKI = project('PROJ-026', 'MemoWikis', 'ws-default', 'memo-wikis');
const ATLAS = project('PROJ-028', 'Schulatlas', 'ws-school', 'schulatlas');

async function openBoard(page: Page, defaults: Project[], school: Project[], scope: string): Promise<void> {
  await page.route(/\/api\/(?:v1\/)?workspaces(?:\?[^/]*)?$/, route => route.request().method() === 'GET'
    ? route.fulfill({ json: [['ws-default', 'Default', defaults], ['ws-school', 'Schule im Aufbruch', school]]
      .map(([id, displayName, projects], sortOrder) => ({ id, displayName, projects, sortOrder, isDefault: sortOrder === 0,
        color: null, createdAt: '2026-01-01T00:00:00Z' })) }) // fixed-date: registry fixture
    : route.fallback());
  await page.addInitScript(value => localStorage.setItem('studio.workspaceScope', value), scope);
  await page.goto('/#/board');
  await expect(page.getByTestId('server-checkout-board-notice')).toBeVisible();
}

async function capture(page: Page, name: string): Promise<void> {
  mkdirSync(results, { recursive: true });
  const notice = page.getByTestId('server-checkout-board-notice');
  for (const width of [1400, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await notice.scrollIntoViewIfNeeded();
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(overflow).toBeLessThanOrEqual(0);
      const inner = await notice.evaluate(node => node.scrollWidth - node.clientWidth);
      expect(inner).toBeLessThanOrEqual(0);
      const box = (await notice.boundingBox())!;
      expect(box.x).toBeGreaterThanOrEqual(0);
      expect(box.x + box.width).toBeLessThanOrEqual(width);
      await page.screenshot({ path: join(results, `${name}-${width}-${theme}.png`) });
    }
  }
  await page.setViewportSize({ width: 1400, height: 900 });
}

test.use({ viewport: { width: 1400, height: 900 }, reducedMotion: 'reduce' });

test('one project of the chosen workspace is one line', async ({ page }) => {
  await openBoard(page, [WIKI], [ATLAS], 'ws-school');
  const lines = page.getByTestId('server-checkout-board-line');
  await expect(lines).toHaveCount(1);
  await expect(lines).toContainText('Schulatlas');
  expect((await lines.boundingBox())!.height).toBeLessThan(40);
  await capture(page, 'one-project');
});

test('two projects share one notice and each button starts its own checkout', async ({ page }) => {
  await openBoard(page, [WIKI], [ATLAS], '');
  const lines = page.getByTestId('server-checkout-board-line');
  await expect(lines).toHaveCount(2);
  await expect(page.getByTestId('server-checkout-board-headline')).toHaveCount(1);
  await capture(page, 'two-projects');

  await page.route('**/api/projects/*/server-checkout', route => route.request().url().includes(ATLAS.id)
    ? route.fulfill({ status: 409, json: { error: 'The clone was refused: authentication failed for the repository.' } })
    : route.fulfill({ json: { projectId: WIKI.id, state: 'running', step: 'clone', repositoryUrl: WIKI.repositoryUrl,
      repositoryPath: null, branch: null, error: null } }));
  await page.getByRole('button', { name: 'Create server checkout for MemoWikis' }).click();
  await page.getByRole('button', { name: 'Create server checkout for Schulatlas' }).click();
  await expect(lines.nth(0)).toHaveAttribute('data-state', 'running');
  await expect(lines.nth(1)).toHaveAttribute('data-state', 'failed');
  await expect(page.getByRole('button', { name: 'Try again for Schulatlas' })).toBeVisible();
  await capture(page, 'running-and-failed');
});

test('a fourth project opens on demand', async ({ page }) => {
  await openBoard(page, [WIKI, project('PROJ-030', 'Library', 'ws-default', 'library'),
    project('PROJ-031', 'Tools', 'ws-default', 'tools')], [ATLAS], '');
  const lines = page.getByTestId('server-checkout-board-line');
  await expect(lines).toHaveCount(3);
  await capture(page, 'four-projects');
  await page.getByRole('button', { name: '1 more project' }).click();
  await expect(lines).toHaveCount(4);
  await capture(page, 'four-projects-open');
});

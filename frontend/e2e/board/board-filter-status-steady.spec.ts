import { expect, test, type Page } from '@playwright/test';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { setTheme } from '../helpers/theme';

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce' });

/**
 * AGT-5129: the board filter's full-board load status sits in a slot of
 * fixed height, so showing and hiding "Loading matching cards…" does not
 * move the lanes.
 */
async function openFilteredBoard(page: Page) {
  const [project] = await api<{ name: string; path: string }[]>('/api/watch-paths');
  expect(project).toBeDefined();
  const now = Date.now();
  function card(key: string, title: string, state: string, order: number) {
    const id = 'task-fixture-' + order;
    const enteredLaneAt = new Date(now - (order * 31 + 90) * 60_000).toISOString();
    return {
      id, key, title, state, order, taskKey: project.path + '::' + id,
      projectName: project.name, watchPath: project.path,
      folderPath: project.path + '/' + state + '/' + id,
      enteredLaneAt, createdAt: enteredLaneAt, lastActivity: enteredLaneAt,
      agent: 'claude', cliType: 'claude', model: 'claude-opus-4-7',
      taskType: 'feature', tags: [],
    };
  }
  const recent = card('QA-132', 'Clarify the merge readiness check', '6-completed', 10);
  const older = card('QA-134', 'Clarify the release checklist wording', '6-completed', 12);
  const windowed = {
    ready: [card('QA-125', 'Clarify review starts in the activity feed', '2-ready', 3)],
    completed: [recent],
    laneTotals: { completed: 2 },
  };
  const full = { ...windowed, completed: [recent, older], laneTotals: undefined };

  let releaseFullBoard!: () => void;
  const fullBoardGate = new Promise<void>(resolve => { releaseFullBoard = resolve; });
  const fullReads: string[] = [];
  await page.route('**/api/v1/studio/board**', async route => {
    if (new URL(route.request().url()).searchParams.get('full') === 'true') {
      fullReads.push(route.request().url());
      await fullBoardGate;
      await route.fulfill({ json: full });
      return;
    }
    await route.fulfill({ json: windowed });
  });
  await page.goto('/#/board');
  await expect(page.getByTestId('task-card').first()).toBeVisible();
  return { releaseFullBoard, fullReads };
}

test('the board filter load status does not move the lanes', async ({ page }) => {
  const { releaseFullBoard, fullReads } = await openFilteredBoard(page);
  const search = page.getByTestId('studio-viewbar').getByRole('searchbox', { name: 'Filter key, title or model' });
  await search.fill('clarify');

  const status = page.getByTestId('board-filter-status');
  await expect(status.getByText('Loading matching cards…')).toBeVisible();
  const firstCard = page.getByTestId('task-card').filter({ hasText: 'QA-125' });
  const loadingTop = (await firstCard.boundingBox())!.y;
  const resultsDir = process.env['JOB_RESULTS_DIR'] ?? test.info().outputDir;
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultsDir, `board-filter-status-loading-${theme}.png`) });
  }

  releaseFullBoard();
  await expect(page.getByTestId('task-card').filter({ hasText: 'QA-134' })).toBeVisible();
  await expect(status.getByText('Loading matching cards…')).toHaveCount(0);
  await expect(status).toBeVisible();
  expect((await firstCard.boundingBox())!.y).toBe(loadingTop);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultsDir, `board-filter-status-loaded-${theme}.png`) });
  }
  expect(fullReads.length).toBeLessThanOrEqual(1);
});

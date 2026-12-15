import { expect, test } from '@playwright/test';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';
import { installSyntheticBoard, syntheticBoard } from './large-board.fixture';

const size = 2_000;
const baseline = process.env.BOARD_PERF_BASELINE === '1';

test.use({ viewport: { width: 1440, height: 900 } });

test('large completed board shows totals and loads 50 more on demand', async ({ context, page }) => {
  test.setTimeout(baseline ? 240_000 : 120_000);
  const { grouped } = syntheticBoard(size);
  const completed = grouped.ready.map((task, index) => {
    const enteredLaneAt = new Date(Date.UTC(2026, 10, 5, 9, index)).toISOString();
    return { ...task, key: task.id, state: '6-completed', enteredLaneAt, lastActivity: enteredLaneAt };
  }).reverse();
  await installSyntheticBoard(page, 0);
  await page.addInitScript(() => {
    const tasks: number[] = [];
    Object.assign(window, { boardLongTasks: tasks });
    new PerformanceObserver(list => {
      for (const entry of list.getEntries()) tasks.push(entry.duration);
    }).observe({ type: 'longtask', buffered: true });
  });
  await page.route('**/api/projects/*/deploy/lanes', route => route.fulfill({ json: {
    projectId: completed[0].projectName,
    columns: [{
      id: 'integrated', name: 'Integrated', pendingApproval: null, landed:
        completed.map(task => ({ key: task.key, releaseVersion: null, rolledBack: false })),
      waiting: [], rolledBack: [],
    }],
  } }));
  const references = completed.map(({ projectName, key, enteredLaneAt }) => ({ projectName, key, enteredLaneAt }));
  await page.route('**/api/v1/studio/board**', route => {
    const params = new URL(route.request().url()).searchParams;
    const keys = params.getAll('card');
    const expanded = params.get('expand');
    if (keys.length > 0) expect(keys).toHaveLength(50);
    if (expanded) expect(expanded).toBe('completed:1');

    return route.fulfill({ json: {
      ...grouped, ready: [],
      completed: keys.length > 0
        ? completed.filter(task => keys.includes(`${task.projectName}::${task.key}`))
        : completed.slice(0, baseline ? size : expanded ? 70 : 20),
      ...(baseline || keys.length > 0 ? {} : { laneTotals: { completed: size }, laneReferences: { completed: references } }),
    } });
  });

  await page.goto('/#/board');
  const integrated = page.getByTestId('delivery-column-integrated');
  const accepted = page.getByTestId('lane-scroll-6-completed');
  await expect(page.getByTestId('lane-count-6-completed')).toHaveText(String(size));
  await expect(page.getByTestId('delivery-column-count-integrated')).toHaveText(String(size), { timeout: baseline ? 180_000 : 10_000 });
  await expect(integrated.locator('app-job-card')).toHaveCount(baseline ? size : 20);

  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  const cdp = await context.newCDPSession(page);
  await cdp.send('HeapProfiler.collectGarbage');
  const { nodes: browserNodes } = await cdp.send('Memory.getDOMCounters');
  const domNodes = await page.evaluate(() => {
    const tree = document.createTreeWalker(document, NodeFilter.SHOW_ALL);
    let count = 0;
    while (tree.nextNode()) count++;
    return count;
  });
  const longestTaskMs = await page.evaluate(() =>
    Math.max(0, ...(window as Window & { boardLongTasks: number[] }).boardLongTasks));
  console.log(`COMPLETED_BOARD ${JSON.stringify({ baseline, domNodes, browserNodes, longestTaskMs })}`);
  if (baseline) return;

  expect(await accepted.locator('app-job-card').count()).toBeGreaterThan(0);
  expect(await accepted.locator('app-job-card').count()).toBeLessThanOrEqual(20);
  await expect(page.getByTestId('board-group-sum-done')).toHaveText(String(size));
  await expect(integrated.getByTestId('delivery-landed-card').first()).toHaveAttribute('data-card-key', completed[0].key);
  expect(domNodes).toBeLessThanOrEqual(15_000);
  expect(longestTaskMs).toBeLessThan(1_000);

  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
  const results = process.env.JOB_RESULTS_DIR;
  if (results) {
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(results, `completed-board-${theme}.png`) });
    }
  }

  await integrated.getByTestId('delivery-show-more-integrated').click();
  await expect(integrated.locator('app-job-card')).toHaveCount(70);
  await expect(integrated.getByTestId('delivery-landed-card').last()).toHaveAttribute('data-card-key', completed[69].key);
  await expect(page.getByTestId('delivery-column-count-integrated')).toHaveText(String(size));

  const next = page.waitForRequest(request => new URL(request.url()).searchParams.get('expand') === 'completed:1');
  await page.getByTestId('lane-show-more-6-completed').click();
  await next;
  await expect(page.getByTestId('lane-show-more-6-completed')).toHaveText('Show more (1930 remaining)');
  await expect(page.getByTestId('lane-count-6-completed')).toHaveText(String(size));
});

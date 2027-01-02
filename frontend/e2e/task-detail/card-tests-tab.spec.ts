import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import { api } from '../helpers/api';
import { createJob, getJob, moveJob } from '../helpers/jobs';
import { openPane } from '../helpers/task-panes';
import { setSettledTheme } from '../helpers/theme';
import { cardTests, deliveredCardTests } from '../../src/app/features/task-detail/components/card-tests/testing/card-tests-fixtures';
import { cardFigures } from '../../src/app/features/task-detail/components/card-figures/testing/card-figures-fixtures';

/** AGT-5863: the Tests tab with fixture data; the read itself has server tests over a real repository. */
test.setTimeout(180_000);

const shots = join(process.env['JOB_RESULTS_DIR'] ?? 'test-results', 'tests');

test('the Tests tab switches new and all tests, links to the code and fits a phone', async ({ page }) => {
  mkdirSync(shots, { recursive: true });
  const [watchPath] = await api<{ path: string }[]>('/api/watch-paths');
  const created = await createJob({ id: `e2e-card-tests-${Date.now()}`, title: 'Tests tab shows what a card tested',
    watchPath: watchPath.path, targetState: '2-ready', requiresIntegration: false });
  const card = await getJob(created.id, watchPath.path) as unknown as { key?: string; id: string };
  await moveJob(created.id, watchPath.path, '5-human-review');
  let view = deliveredCardTests();
  await page.route(/\/api\/tasks\/[^/]+\/tests(?:\?|$)/, route => route.fulfill({ json: view }));
  // The count beside the tab comes from the figures of Overview (AGT-5867).
  await page.route(/\/api\/tasks\/[^/]+\/figures(?:\?|$)/, route => route.fulfill({
    json: cardFigures({ tests: { ...cardFigures().tests!, tests: view.totals.tests } }) }));

  const open = async () => {
    await page.goto(`/?job=${encodeURIComponent(created.id)}&watchPath=${encodeURIComponent(watchPath.path)}`);
    await openPane(page, 'tests', 30_000);
    await expect(page.getByTestId('card-test-figures')).toBeVisible({ timeout: 30_000 });
  };

  await page.setViewportSize({ width: 1440, height: 1500 });
  await open();
  await expect(page.getByTestId('task-pane-tab-tests')).toContainText('13');
  const files = page.getByTestId(/^card-test-file-/);
  await expect(files).toHaveCount(4);
  await page.getByTestId('card-tests-all').click();
  await expect(files).toHaveCount(6);
  await page.getByTestId('card-tests-new').click();
  const file = page.getByTestId('card-test-file-backend.Tests/CartEndpointTests.cs');
  await file.getByRole('button').click();
  const name = file.getByRole('link', { name: 'Adds an item to an empty cart' });
  await expect(name).toHaveAttribute('href', new RegExp(`^#/tasks/${card.key ?? created.id}/code$`, 'i'));
  await page.getByTestId('card-check-failures').click();
  await expect(page.getByTestId('card-failed-check')).toHaveCount(3);

  for (const [width, height, theme] of [[1440, 1500, 'light'], [1440, 900, 'light'], [1440, 1500, 'dark'],
    [1440, 900, 'dark'], [390, 844, 'light']] as const) {
    await page.setViewportSize({ width, height });
    await setSettledTheme(page, theme);
    await page.mouse.move(0, 0);
    await page.screenshot({ path: join(shots, `after-${width}-${theme}${height === 1500 ? '-full' : ''}--mocked.png`) });
    const overflow = await page.getByTestId('detail-panes').evaluate(element => element.scrollWidth - element.clientWidth);
    expect(overflow, `${width} px has no horizontal page scroll`).toBeLessThanOrEqual(1);
  }
  // A tall phone screen shows every panel; each table scrolls in its own area.
  await page.setViewportSize({ width: 390, height: 2800 });
  await page.screenshot({ path: join(shots, 'after-390-light-all-panels--mocked.png') });
  const table = page.getByTestId('card-test-rounds').locator('.scroll');
  expect(await table.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(true);
  // All panels share their left and right edges.
  const edges = await page.locator('app-card-tests section.tests-panel, app-card-tests .figures').evaluateAll(panels =>
    panels.map(panel => panel.getBoundingClientRect()).map(box => `${Math.round(box.left)}-${Math.round(box.right)}`));
  expect(new Set(edges).size).toBe(1);

  await page.setViewportSize({ width: 1440, height: 900 });
  await name.click();
  await expect(page.getByTestId('task-pane-tab-code')).toHaveAttribute('aria-selected', 'true');

  view = cardTests();
  await open();
  await expect(page.getByTestId('card-test-files-empty')).toHaveText('This card has no delivery yet.');
  await expect(page.getByTestId('card-test-rounds-empty')).toBeVisible();
  await setSettledTheme(page, 'light');
  await page.screenshot({ path: join(shots, 'after-1440-light-empty--mocked.png') });
});

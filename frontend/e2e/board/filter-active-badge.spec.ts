import { test, expect } from '@playwright/test';
import { openBoardFilters } from '../helpers/studio-nav';

/**
 * F59 - Filter-active count on the board toolbar's Filters button (the
 * activity-bar icon before AGT-5019), the filter panel's "Clear filters"
 * button, and the empty-state banner above the board when all tasks are
 * filtered away.
 */
test.describe('Filter-active badge (F59)', () => {
  async function openBoard(page: import('@playwright/test').Page): Promise<void> {
    const trigger = page.getByTestId('studio-project-picker-trigger');
    await expect(trigger).toBeVisible({ timeout: 10_000 });
    await trigger.click();
    const allItem = page.getByTestId('studio-project-picker-item-__all__');
    await expect(allItem).toBeVisible({ timeout: 5000 });
    await allItem.click();
    await expect(page.getByTestId('studio-board')).toBeVisible({ timeout: 10_000 });
  }

  test.beforeEach(async ({ page }) => {
    // Stub the UpdateService status endpoint so a stuck rollback modal
    // never blocks the UI (the update service runs on port 5039).
    await page.route('**/update/status', route =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({ phase: 'idle', isRunning: false, behindBy: 0 }),
      })
    );

    await page.addInitScript(() => {
      localStorage.setItem('activeProjects', '[]');
    });
    await page.goto('/');
    await page.waitForLoadState('domcontentloaded');
    await page.waitForTimeout(2000);
    await openBoard(page);
  });

  test('board Filters button shows a count when a filter is active', async ({ page }) => {
    const count = page.getByTestId('studio-board-filters-count');
    await expect(page.getByTestId('studio-board-filters-toggle')).toBeVisible();
    await expect(count).toHaveCount(0);

    await openBoardFilters(page);
    await page.getByTestId('kanban-filter-type-bug').click();

    await expect(count).toBeVisible();
    await expect(count).toHaveText('1');
  });

  test('project scope does not count as an active filter', async ({ page }) => {
    const trigger = page.getByTestId('studio-project-picker-trigger');
    await expect(trigger).toBeVisible();
    await trigger.click();

    const projectItems = page
      .locator('[data-testid^="studio-project-picker-item-"]')
      .filter({ hasNotText: 'All projects' });
    const projectCount = await projectItems.count();
    test.skip(projectCount === 0, 'No project item available to scope the board.');

    await projectItems.first().click();
    await expect(page.getByTestId('studio-board')).toBeVisible({ timeout: 10_000 });

    // AGT-2035: the compact-visibility toggle was removed (card density abolished);
    // project scope alone must still not register as an active filter.
    await expect(page.getByTestId('studio-board-filters-count')).toHaveCount(0);

    await openBoardFilters(page);
    await page.getByTestId('kanban-filter-type-bug').click();

    const count = page.getByTestId('studio-board-filters-count');
    await expect(count).toBeVisible();
    await expect(count).toHaveText('1');
  });

  test('empty-state banner appears when search produces zero matches', async ({ page }) => {
    await openBoardFilters(page);

    const searchInput = page.getByTestId('kanban-filter-sidesheet-search');
    await expect(searchInput).toBeVisible();
    await searchInput.fill('zzz_no_match_f59_' + Date.now());

    const banner = page.getByTestId('board-filter-empty-hint');
    await expect(banner).toBeVisible({ timeout: 5000 });
    await expect(banner).toContainText('0 tasks for filter Search:');

    const clearBtn = page.getByTestId('board-filter-empty-hint-clear');
    await expect(clearBtn).toBeVisible();
    await clearBtn.click({ force: true });

    await expect(banner).toHaveCount(0);
  });

  test('empty-state banner shows filter count when faceted filter active', async ({ page }) => {
    await openBoardFilters(page);

    const searchInput = page.getByTestId('kanban-filter-sidesheet-search');
    await searchInput.fill('zzz_no_match_f59_' + Date.now());
    await page.getByTestId('kanban-filter-type-bug').click();

    const banner = page.getByTestId('board-filter-empty-hint');
    await expect(banner).toBeVisible({ timeout: 5000 });
    await expect(banner).toContainText('0 tasks for filters Search:');
    await expect(banner).toContainText('Type:');
  });

  test('filter panel "Clear filters" clears the active filters and the count', async ({ page }) => {
    const panel = await openBoardFilters(page);

    const clearAll = panel.getByRole('button', { name: 'Clear filters' });
    await expect(clearAll).toBeDisabled();

    await page.getByTestId('kanban-filter-type-bug').click();

    const count = page.getByTestId('studio-board-filters-count');
    await expect(count).toBeVisible();
    await expect(clearAll).toBeEnabled();

    await clearAll.click();

    await expect(clearAll).toBeDisabled();
    await expect(count).toHaveCount(0);
  });
});

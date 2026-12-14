import { test, expect } from '@playwright/test';
import { listJobs } from '../helpers/jobs';

/**
 * Verifies that pressing F5 (page reload) while viewing a job detail keeps
 * the user on the detail view for the same job rather than returning to the
 * board.
 *
 * Implementation: opening a task writes its canonical `#/tasks/<key>` route,
 * and the route restores the task view on startup. In the Increment 3 shell
 * (AGT-5019) the sidebar Taskboard item leaves the task view.
 */

test.describe('Job detail view — F5 / page refresh', () => {
  test('URL names the task when detail is open', async ({ page }) => {
    const jobs = await listJobs();
    if (jobs.length === 0) {
      test.skip();
      return;
    }

    await page.goto('/#/board');

    // Click the first visible task card on the board.
    const firstCard = page.getByTestId('task-card').first();
    await expect(firstCard).toBeVisible({ timeout: 10_000 });
    await firstCard.getByTestId('task-card-title').click();

    await expect(page).toHaveURL(/#\/tasks\/[^/?&]+/, { timeout: 5_000 });
  });

  test('detail view is restored after page reload', async ({ page }) => {
    const jobs = await listJobs();
    if (jobs.length === 0) {
      test.skip();
      return;
    }

    await page.goto('/#/board');

    const firstCard = page.getByTestId('task-card').first();
    await expect(firstCard).toBeVisible({ timeout: 10_000 });

    // Capture the task title shown in the card before clicking.
    const jobTitle = await firstCard.getByTestId('task-card-title').textContent();

    await firstCard.getByTestId('task-card-title').click();

    // Wait for the task view to appear.
    const detail = page.getByTestId('studio-task');
    await expect(detail).toBeVisible({ timeout: 5_000 });

    // Reload the page (simulate F5).
    await page.reload();

    // After reload the detail view should still be open (not the board).
    await expect(detail).toBeVisible({ timeout: 10_000 });

    // The same task title should be named in the view bar.
    if (jobTitle) {
      await expect(page.getByTestId('studio-view-title')).toContainText(jobTitle.trim().slice(0, 30), { timeout: 5_000 });
    }
  });

  test('leaving detail clears the task route', async ({ page }) => {
    const jobs = await listJobs();
    if (jobs.length === 0) {
      test.skip();
      return;
    }

    await page.goto('/#/board');

    const firstCard = page.getByTestId('task-card').first();
    await expect(firstCard).toBeVisible({ timeout: 10_000 });
    await firstCard.getByTestId('task-card-title').click();

    await expect(page).toHaveURL(/#\/tasks\//, { timeout: 5_000 });

    // Leave through the sidebar.
    await page.getByTestId('studio-nav-taskboard').click();

    await expect(page).not.toHaveURL(/#\/tasks\//, { timeout: 5_000 });
  });
});

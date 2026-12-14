import { test, expect } from '@playwright/test';

/**
 * The Increment 3 sidebar (AGT-5019) replaced the resizable Explorer panel.
 * It is 212 px wide or the 56 px icon rail; the choice is a UI preference
 * that survives a reload.
 */
test.describe('Studio sidebar collapse', () => {
  test('collapses to the icon rail and keeps the choice across reloads', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.addInitScript(() => {
      if (sessionStorage.getItem('sidebar-collapse-seeded')) return;
      sessionStorage.setItem('sidebar-collapse-seeded', '1');
      try { localStorage.removeItem('atp.studio.sidebarCollapsed.v1'); } catch { /* ignore */ }
    });
    await page.goto('/');

    const sidebar = page.getByTestId('studio-sidebar');
    await expect(sidebar).toBeVisible({ timeout: 10_000 });
    expect(Math.round((await sidebar.boundingBox())!.width)).toBe(212);

    await page.getByTestId('studio-sidebar-collapse').click();
    await expect.poll(async () => Math.round((await sidebar.boundingBox())!.width)).toBe(56);
    await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-label', 'Taskboard');
    expect(await page.evaluate(() => localStorage.getItem('atp.studio.sidebarCollapsed.v1'))).toBe('1');

    await page.reload();
    await expect(page.getByTestId('studio-sidebar')).toBeVisible();
    await expect.poll(async () => Math.round((await page.getByTestId('studio-sidebar').boundingBox())!.width)).toBe(56);

    await page.getByTestId('studio-sidebar-collapse').click();
    await expect.poll(async () => Math.round((await page.getByTestId('studio-sidebar').boundingBox())!.width)).toBe(212);
  });
});

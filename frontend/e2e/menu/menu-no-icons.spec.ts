import { test, expect } from '@playwright/test';
import { openWorkspaceSettings } from '../helpers/studio-nav';

/**
 * Regression cover for the "Menu surfaces are text-only" convention
 * (see AGENTS.md). Any `<app-menu>` panel that opens in the app must
 * not contain decorative leading icons. The `leadingGlyph` chip used
 * by the project picker is allowed; raw `<img>` / `<svg>` /
 * `.app-menu__icon` spans are not.
 *
 * The spec opens two representative panels:
 *   1. The System tools menu in the Workspace settings view bar
 *      (Orchestrator config, Tag manager, ...). It replaced the legacy
 *      header Dev tools menu; the tab right-click menu whose emoji icons
 *      triggered the convention left with the tab strip (AGT-5019).
 *   2. The studio-shell project picker (`leadingGlyph` is allowed —
 *      we assert the panel renders without falling back to icon
 *      spans, but glyph chips remain present).
 *
 * Asserting on `.app-menu__icon` directly is the load-bearing check:
 * the class is removed from the template, so any future
 * `<app-menu-item icon="…">`-style reintroduction would re-add it and
 * break this spec immediately.
 */
test.describe('Menu surfaces are text-only', () => {
  async function bootStudio(page: import('@playwright/test').Page): Promise<void> {
    await page.setViewportSize({ width: 1400, height: 900 });
    await page.goto('/');
    await expect(page.locator('[data-studio="root"]')).toBeVisible({ timeout: 15_000 });
  }

  test('System tools menu contains no icons', async ({ page }) => {
    await bootStudio(page);
    await openWorkspaceSettings(page);
    await page.getByTestId('devtools-menu-trigger').click();

    const panel = page.getByTestId('devtools-menu-panel');
    await expect(panel).toBeVisible({ timeout: 3_000 });
    // The Tag manager row is always present in this menu.
    await expect(panel.getByTestId('devtools-menu-item-tag-manager')).toBeVisible();

    // No raw <img>, no <svg>, no leftover .app-menu__icon spans in the rows.
    await expect(panel.locator('.app-menu__icon')).toHaveCount(0);
    await expect(panel.locator('img')).toHaveCount(0);
    await expect(panel.locator('svg')).toHaveCount(0);

    // Each focusable menu row carries no icon span.
    const items = panel.locator('[role="menuitem"]');
    const count = await items.count();
    for (let i = 0; i < count; i++) {
      await expect(items.nth(i).locator('.app-menu__icon')).toHaveCount(0);
    }

    await page.screenshot({
      path: 'test-results/menu-no-icons-system-tools.png',
      fullPage: false,
    });
  });

  test('project picker leadingGlyph chips render without icon spans', async ({ page }) => {
    await bootStudio(page);

    const trigger = page.getByTestId('studio-project-picker-trigger');
    if (await trigger.count() === 0) {
      test.skip(true, 'No project picker on this layout build.');
      return;
    }
    await trigger.click();
    const panel = page.getByTestId('studio-project-picker-panel');
    await expect(panel).toBeVisible({ timeout: 3_000 });

    // Project rows DO carry coloured initial chips — that's `leadingGlyph`,
    // explicitly allowed by the convention. But no `.app-menu__icon`.
    await expect(panel.locator('.app-menu__glyph').first()).toBeVisible();
    await expect(panel.locator('.app-menu__icon')).toHaveCount(0);
    await expect(panel.locator('img')).toHaveCount(0);
    await expect(panel.locator('svg')).toHaveCount(0);

    await page.screenshot({
      path: 'test-results/menu-no-icons-project-picker.png',
      fullPage: false,
    });
  });
});

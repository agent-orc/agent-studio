import { test, expect } from '@playwright/test';
import { writeFileSync, mkdirSync } from 'node:fs';
import { join } from 'node:path';

/**
 * Verification probe: the orchestrator chat sits as a column INSIDE the
 * studio-shell grid of the Increment 3 shell (AGT-5019): sidebar on the left,
 * main column (header, view bar, view), orchestrator rail on the right and
 * the footer across the bottom. Opening the rail must not push the sidebar or
 * the footer.
 *
 * Captures: full-viewport screenshot with the orchestrator open + bbox
 * geometry of header, footer, sidebar and orchestrator side sheet.
 */
test('orchestrator side sheet renders inside studio-shell body grid', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto('/');

  const studioRoot = page.locator('[data-studio="root"]');
  await expect(studioRoot).toBeVisible({ timeout: 15_000 });

  await page.getByTestId('orch-side-sheet-toggle').click();
  const rail = page.locator('app-orchestrator-side-sheet');
  await expect(rail).toHaveClass(/is-open/, { timeout: 5_000 });
  await page.waitForTimeout(400);

  const outDir = join(process.cwd(), 'test-results', 'verify-orchestrator-inside-shell');
  mkdirSync(outDir, { recursive: true });
  await page.screenshot({ path: join(outDir, 'orchestrator-open.png'), fullPage: false });

  const header = page.getByTestId('studio-titlebar');
  const statusbar = page.getByTestId('studio-statusbar');
  const sidebar = page.getByTestId('studio-sidebar');
  const studioBody = page.getByTestId('studio-body');

  const studioBox = await studioRoot.boundingBox();
  const headerBox = await header.boundingBox().catch(() => null);
  const statusbarBox = await statusbar.boundingBox().catch(() => null);
  const sidebarBox = await sidebar.boundingBox().catch(() => null);
  const studioBodyBox = await studioBody.boundingBox().catch(() => null);
  const railBox = await rail.boundingBox();

  const report = {
    viewport: { width: 1600, height: 1000 },
    studioRoot: studioBox,
    header: headerBox,
    statusbar: statusbarBox,
    sidebar: sidebarBox,
    studioBody: studioBodyBox,
    orchestrator: railBox,
  };
  writeFileSync(join(outDir, 'geometry.json'), JSON.stringify(report, null, 2));

  expect(headerBox, 'header present').not.toBeNull();
  expect(statusbarBox, 'footer present').not.toBeNull();
  expect(sidebarBox, 'sidebar present').not.toBeNull();
  expect(railBox, 'orchestrator side sheet present').not.toBeNull();

  // The footer spans the full studio-root width.
  expect(Math.abs((statusbarBox!.width) - (studioBox!.width))).toBeLessThanOrEqual(4);
  // The sidebar sits at the left edge of studio-root.
  expect(Math.abs((sidebarBox!.x) - (studioBox!.x))).toBeLessThanOrEqual(4);
  // The main column (header included) ends where the orchestrator begins.
  expect(studioBodyBox!.x + studioBodyBox!.width).toBeLessThanOrEqual(railBox!.x + 1);
  expect(headerBox!.x + headerBox!.width).toBeLessThanOrEqual(railBox!.x + 1);
  // The orchestrator sits ABOVE the footer.
  expect(railBox!.y + railBox!.height).toBeLessThanOrEqual(statusbarBox!.y + 1);
});

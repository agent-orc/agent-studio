import { test, expect } from '@playwright/test';
import { writeFileSync, mkdirSync } from 'node:fs';
import { join } from 'node:path';

/**
 * The orchestrator side sheet is hosted inside studio-shell: the trailing
 * grid column beside the main column of the Increment 3 shell (AGT-5019).
 * Opens the rail through the sidebar Chat item, then asserts that the rail
 * sits inside the shell, beside the header and the view, above the footer
 * that spans the whole shell. Captures a screenshot as evidence.
 */

test('orchestrator rail sits inside studio-shell body', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto('/');
  await expect(page.locator('[data-studio="root"]')).toBeVisible({ timeout: 15_000 });

  const chat = page.getByTestId('orch-side-sheet-toggle');
  await expect(chat).toBeVisible();
  await chat.click();
  await expect(chat).toHaveAttribute('aria-pressed', 'true');

  // The host gets .is-open when toggled open; its width grows from 0.
  const rail = page.locator('app-orchestrator-side-sheet');
  await expect(rail).toHaveClass(/is-open/, { timeout: 5_000 });
  await page.waitForTimeout(400);

  const studio = page.locator('[data-studio="root"]');
  const header = page.getByTestId('studio-titlebar');
  const statusbar = page.getByTestId('studio-statusbar');
  const sidebar = page.getByTestId('studio-sidebar');

  const [studioBox, headerBox, statusBox, railBox, sidebarBox] = await Promise.all([
    studio.boundingBox(),
    header.boundingBox(),
    statusbar.boundingBox(),
    rail.boundingBox(),
    sidebar.boundingBox(),
  ]);

  if (!studioBox || !headerBox || !statusBox || !railBox || !sidebarBox) {
    throw new Error(
      `Missing bounding boxes: studio=${!!studioBox} header=${!!headerBox} status=${!!statusBox} rail=${!!railBox} sidebar=${!!sidebarBox}`
    );
  }

  const outDir = join(process.cwd(), 'test-results', 'orch-inside-shell');
  mkdirSync(outDir, { recursive: true });
  writeFileSync(
    join(outDir, 'boxes.json'),
    JSON.stringify({ studio: studioBox, header: headerBox, statusbar: statusBox, rail: railBox, sidebar: sidebarBox }, null, 2)
  );
  await page.screenshot({ path: join(outDir, 'shell-with-orchestrator.png'), fullPage: false });

  const tol = 2; // sub-pixel rounding tolerance
  // The rail docks on the shell's right edge, beside the header and the view.
  expect(railBox.x + railBox.width, 'rail right should be the studio-shell right edge').toBeLessThanOrEqual(
    studioBox.x + studioBox.width + tol
  );
  expect(railBox.x + railBox.width, 'rail docks on the right edge').toBeGreaterThanOrEqual(
    studioBox.x + studioBox.width - tol
  );
  expect(headerBox.x + headerBox.width, 'header ends where the rail begins').toBeLessThanOrEqual(railBox.x + tol);
  expect(sidebarBox.x, 'sidebar stays on the left edge').toBeLessThanOrEqual(studioBox.x + tol);
  // The footer spans the whole shell below the rail.
  expect(railBox.y + railBox.height, 'rail bottom should be above the footer').toBeLessThanOrEqual(statusBox.y + tol);
  expect(statusBox.width, 'footer should span studio-shell width').toBeGreaterThanOrEqual(studioBox.width - tol);

  // Closing through the same item collapses the rail back to ~0 width so
  // the view reclaims the space.
  await chat.click();
  await expect(rail).not.toHaveClass(/is-open/, { timeout: 5_000 });
  await page.waitForTimeout(400);
  const closedRailBox = await rail.boundingBox();
  if (!closedRailBox) throw new Error('rail bounding box missing after close');
  await page.screenshot({ path: join(outDir, 'shell-orchestrator-closed.png'), fullPage: false });
  expect(closedRailBox.width, 'rail should collapse to ~0 when closed').toBeLessThanOrEqual(2);
});

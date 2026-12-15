import { expect, test } from '@playwright/test';

test('opens the project chat dock from the Studio status bar', async ({ page }) => {
  await page.goto('/', { waitUntil: 'domcontentloaded' });

  const panelToggle = page.getByTestId('orch-side-sheet-toggle');
  await panelToggle.click();
  await expect(panelToggle).toHaveAttribute('aria-pressed', 'true');

  const dock = page.getByTestId('orch-side-sheet');
  await expect(dock).toBeVisible();
  await expect(dock.getByTestId('orch-panel-context-identity')).toBeVisible();
  await expect(dock.getByTestId('orchestrator-conversation')).toBeVisible();
  await expect(dock.getByPlaceholder(/Ask about this project/i)).toBeVisible();

  await panelToggle.click();
  await expect(panelToggle).toHaveAttribute('aria-pressed', 'false');
  await expect(dock).not.toBeVisible();
});

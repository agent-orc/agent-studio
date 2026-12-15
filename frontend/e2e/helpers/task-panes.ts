import { expect, type Page } from '@playwright/test';

/** The panes of the Increment 3 task detail (AGT-5021). */
export type TaskPane = 'brief' | 'concept' | 'runs' | 'review' | 'changes' | 'relations' | 'result';

/** The tabs inside the panes, by the id their `prompt-tab-<id>` test id carries. */
export type TaskPaneTab = 'overview' | 'prompt' | 'description' | 'concept' | 'pipeline' | 'timeline' | 'evidence' | 'code-review';

const PANE_OF_TAB: Readonly<Record<TaskPaneTab, TaskPane>> = {
  overview: 'brief',
  prompt: 'brief',
  description: 'brief',
  concept: 'concept',
  pipeline: 'runs',
  timeline: 'runs',
  evidence: 'review',
  'code-review': 'review',
};

/** Shows a pane of the open task detail through its pane tab. */
export async function openPane(page: Page, pane: TaskPane, timeout = 15_000): Promise<void> {
  await expect(page.getByTestId('detail-panes')).toBeVisible({ timeout });
  const section = page.locator(`[data-task-section="${pane}"]`);
  if (await section.count()) {
    await section.scrollIntoViewIfNeeded({ timeout });
    if (pane === 'changes') await expect(section.getByTestId('pane-git')).toBeVisible({ timeout });
    return;
  }
  const tab = page.getByTestId(`task-pane-tab-${pane}`);
  const row = page.locator('app-pane-tabs.detail__pane-tabs');
  await expect(row.getByRole('tab').first()).toBeVisible({ timeout });
  // A narrow row keeps the open pane inline and lists the rest under its More menu.
  if (!await tab.isVisible()) {
    await row.getByTestId('pane-tabs-overflow').click();
    await page.getByTestId(`pane-tabs-overflow-item-${pane}`).click();
  } else if (await tab.getAttribute('aria-selected') !== 'true') {
    await tab.click();
  }
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

/** Shows the pane that holds a tab and selects that tab (the old prompt-pane tabs). */
export async function openPaneTab(page: Page, tab: TaskPaneTab, timeout = 15_000): Promise<void> {
  await openPane(page, PANE_OF_TAB[tab], timeout);
  const button = page.getByTestId(`prompt-tab-${tab}`);
  await expect(button).toBeVisible();
  if (await button.getAttribute('aria-selected') !== 'true') await button.click();
  await expect(button).toHaveAttribute('aria-selected', 'true');
}

/** The Pipeline of the Runs pane, which used to sit in the Overview tab. */
export async function openPipeline(page: Page, timeout = 15_000): Promise<void> {
  await openPaneTab(page, 'pipeline', timeout);
}

/** Opens the deck (model, thinking level, pin mode, worktree), closed by default. */
export async function openDeck(page: Page, timeout = 15_000): Promise<void> {
  const toggle = page.getByTestId('deck-toggle');
  await expect(toggle).toBeVisible({ timeout });
  if (await toggle.getAttribute('aria-expanded') !== 'true') await toggle.click();
  await expect(page.getByTestId('deck-body')).toBeVisible();
}

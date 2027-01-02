import { expect, type Page } from '@playwright/test';

import type { TaskDetailPane } from '../../src/app/core/navigation/task-detail-pane';

const OLD_PANES = {
  runs: 'activity', review: 'team', changes: 'code', result: 'overview', relations: 'related',
} as const;
export type TaskPane = TaskDetailPane | keyof typeof OLD_PANES;

/** The tabs inside the panes, by the id their `prompt-tab-<id>` test id carries. */
export type TaskPaneTab = 'overview' | 'prompt' | 'description' | 'concept' | 'pipeline' | 'timeline' | 'evidence' | 'code-review';

const PANE_OF_TAB: Readonly<Record<TaskPaneTab, TaskPane>> = {
  overview: 'overview',
  prompt: 'brief',
  description: 'brief',
  concept: 'concept',
  pipeline: 'activity',
  timeline: 'activity',
  evidence: 'team',
  'code-review': 'team',
};

/** Shows a pane of the open task detail through its pane tab. */
export async function openPane(page: Page, pane: TaskPane, timeout = 15_000): Promise<void> {
  await expect(page.getByTestId('detail-panes')).toBeVisible({ timeout });
  const id = pane in OLD_PANES ? OLD_PANES[pane as keyof typeof OLD_PANES] : pane;
  const tab = page.getByTestId(`task-pane-tab-${id}`);
  await expect(tab).toBeVisible({ timeout });
  if (await tab.getAttribute('aria-selected') !== 'true') await tab.click({ timeout });
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

/** Shows the pane that holds a tab and selects that tab (the old prompt-pane tabs). */
export async function openPaneTab(page: Page, tab: TaskPaneTab, timeout = 15_000): Promise<void> {
  await openPane(page, PANE_OF_TAB[tab], timeout);
  if (['overview', 'concept'].includes(tab)) return;
  const button = page.getByTestId(`prompt-tab-${tab}`);
  if (PANE_OF_TAB[tab] === 'brief') {
    // The documents and the prompt record stand below the full brief.
    const full = page.getByTestId('brief-form-full');
    await expect(full).toBeVisible({ timeout });
    if (await full.getAttribute('aria-pressed') !== 'true') await full.click();
  }
  await expect(button).toBeVisible();
  if (await button.getAttribute('aria-selected') !== 'true') await button.click();
  await expect(button).toHaveAttribute('aria-selected', 'true');
}

/** Open the pipeline within Activity. */
export async function openPipeline(page: Page, timeout = 15_000): Promise<void> {
  await openPaneTab(page, 'pipeline', timeout);
}

export async function openDeck(page: Page, timeout = 15_000): Promise<void> {
  await openPane(page, 'related', timeout);
  await expect(page.getByTestId('deck-body')).toBeVisible();
}

/**
 * Navigation in the Increment 3 Studio shell (AGT-5019).
 *
 * The sidebar replaced the activity bar, the editor tab strip and the header
 * More menu. Specs reach a view through its sidebar item (or the view tabs of
 * its area in the view bar) instead of an activity-bar button or a tab:
 *
 * | Retired entry point                  | Increment 3 entry point                      |
 * |--------------------------------------|----------------------------------------------|
 * | activity bar Explorer panel          | `openProjectDirectory` (Projects page)       |
 * | activity bar Filters panel           | `openBoardFilters` (board toolbar Filters)   |
 * | activity bar Activity / Chats panels | Overview area: Activity, Chat sessions tabs  |
 * | activity bar Agents / CLI panel      | Workspace settings (CLI management)          |
 * | header Settings, Team, Magazine      | sidebar Workspace settings, Team, Overview   |
 * | header Project Chat                  | sidebar Chat                                 |
 * | header Environment                   | Operations area: Environment view tab        |
 * | editor tab strip                     | the view bar title (`studio-view-title`)     |
 */
import { expect, type Locator, type Page } from '@playwright/test';

export type StudioNavItem =
  | 'overview' | 'taskboard' | 'projects' | 'decisions' | 'chat'
  | 'documents' | 'wiki' | 'goals' | 'team' | 'instructions'
  | 'development' | 'delivery' | 'operations' | 'insights'
  | 'users' | 'installation' | 'settings' | 'style-system';

/** Click a sidebar item. Below 820 px the sidebar is a drawer, opened first. */
export async function openSidebarItem(page: Page, item: StudioNavItem): Promise<void> {
  const entry = page.getByTestId(`studio-nav-${item}`);
  if (!(await entry.isVisible())) {
    const menu = page.getByTestId('studio-nav-menu');
    if (await menu.isVisible()) await menu.click();
  }
  await entry.click();
}

/** Open a view tab of the active area (for example `hosts` under Operations). */
export async function openAreaView(page: Page, item: StudioNavItem, view: string): Promise<void> {
  await openSidebarItem(page, item);
  await page.getByTestId(`studio-view-tab-${view}`).click();
}

/** The project directory: every workspace with its projects (the former Explorer panel). */
export async function openProjectDirectory(page: Page): Promise<Locator> {
  await openSidebarItem(page, 'projects');
  const directory = page.getByTestId('studio-projects');
  await expect(directory).toBeVisible({ timeout: 20_000 });
  return directory;
}

/** The Taskboard filter panel (the former activity-bar Filters panel). */
export async function openBoardFilters(page: Page): Promise<Locator> {
  if (!(await page.getByTestId('studio-board-actions').isVisible())) await openSidebarItem(page, 'taskboard');
  const panel = page.getByTestId('studio-board-filters');
  if (!(await panel.isVisible())) await page.getByTestId('studio-board-filters-toggle').click();
  await expect(panel).toBeVisible();
  return panel;
}

/** The Workspace settings view (the former header Settings button). */
export async function openWorkspaceSettings(page: Page): Promise<Locator> {
  await openSidebarItem(page, 'settings');
  const settings = page.getByTestId('workspace-settings-inline');
  await expect(settings).toBeVisible({ timeout: 20_000 });
  return settings;
}

/** The orchestrator chat sessions page (the former sidebar Chats panel). */
export async function openChatSessions(page: Page): Promise<Locator> {
  await openAreaView(page, 'overview', 'chats');
  const sessions = page.getByTestId('studio-chats');
  await expect(sessions).toBeVisible({ timeout: 20_000 });
  return sessions;
}

/** The view bar names the open view; it replaced the active editor tab. */
export function viewTitle(page: Page): Locator {
  return page.getByTestId('studio-view-title');
}

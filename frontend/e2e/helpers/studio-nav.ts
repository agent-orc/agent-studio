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
 * | Documents list (AGT-5022)            | `openDocumentsList` (Documents opens a board) |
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

/**
 * Open a view tab of the active area (for example `hosts` under Operations).
 * On a narrow view bar the tab can sit in the "More tabs" overflow menu, and it
 * moves there only once the tab widths are measured (detaching the inline tab
 * under a pending click), so retry until one click lands.
 */
export async function openAreaView(page: Page, item: StudioNavItem, view: string): Promise<void> {
  await openSidebarItem(page, item);
  const tab = page.getByTestId(`studio-view-tab-${view}`);
  await expect(async () => {
    // A previous attempt can leave the overflow menu open over the view bar.
    if (await page.getByTestId('pane-tabs-overflow-panel').isVisible()) await page.keyboard.press('Escape');
    if (await tab.isVisible()) {
      await tab.click({ timeout: 2_000 });
    } else {
      await page.getByTestId('studio-viewbar').getByTestId('pane-tabs-overflow').click({ timeout: 2_000 });
      await page.getByTestId(`pane-tabs-overflow-item-${view}`).click({ timeout: 2_000 });
    }
  }).toPass({ timeout: 15_000 });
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

/**
 * The Documents list. The sidebar Documents item opens the board by state
 * (AGT-5022); the list is the other choice of the view switch.
 */
export async function openDocumentsList(page: Page): Promise<Locator> {
  await openSidebarItem(page, 'documents');
  const overview = page.getByTestId('workbench-overview');
  await expect(overview).toBeVisible({ timeout: 20_000 });
  await overview.getByRole('group', { name: 'Documents view' }).getByRole('button', { name: 'List' }).click();
  await expect(page.getByTestId('document-board')).toHaveCount(0);
  return overview;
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

/** Select a section within a Workspace settings group. */
export async function selectWorkspaceSettingsSection(
  page: Page, group: string, section: string, options?: { timeout?: number; force?: boolean },
): Promise<void> {
  const tabs = page.getByTestId('workspace-settings-rail');
  const picker = page.getByTestId('workspace-settings-picker').locator('select');
  await expect(tabs.or(picker).filter({ visible: true })).toBeVisible();
  if (await picker.isVisible()) {
    await picker.selectOption(section);
    return;
  }
  const link = page.getByTestId(`workspace-settings-rail-${section}`);
  if (!(await link.isVisible())) {
    const tab = tabs.getByTestId(`workspace-settings-group-${group}`);
    if (await tab.isVisible()) {
      await tab.click(options);
    } else {
      await tabs.getByTestId('pane-tabs-overflow').click(options);
      await tabs.getByTestId(`pane-tabs-overflow-item-${group}`).click(options);
    }
  }
  await link.click(options);
}

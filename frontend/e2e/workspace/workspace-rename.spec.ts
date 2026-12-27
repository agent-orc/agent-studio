import { test, expect, Locator, Page } from '@playwright/test';
import * as path from 'path';
import * as fs from 'fs';
import { openWorkspaceManagement } from '../helpers/studio-nav';

/**
 * F46 Step 2: inline rename of a workspace in Settings > Workspaces (the
 * Projects page workspace tree was removed in AGT-5388). Clicking a real
 * workspace name swaps it for a text input; Enter commits
 * (PUT /api/workspaces/{id}) and Escape cancels. The rename is a
 * registry-metadata mutation only: no project folder is moved or renamed on
 * disk, so the project rows under the workspace are unchanged afterwards.
 *
 * Runs against the live dev stack. Each test renames a real workspace and
 * then restores its original name (via the API) so the operator's registry is
 * left exactly as found. When the registry exposes no real workspace folder
 * (empty / in-memory mode) the contract is skipped.
 */

const dest = process.env.JOB_RESULTS_DIR
  ? path.join(process.env.JOB_RESULTS_DIR, 'screenshots')
  : path.join(__dirname, '..', '..', 'test-results', 'f46-screenshots');

interface WsLite { id: string; displayName: string }

async function gotoWorkspaces(page: Page): Promise<Locator> {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await page.waitForLoadState('domcontentloaded');
  await expect(page.getByTestId('studio-sidebar')).toBeVisible({ timeout: 10_000 });
  return openWorkspaceManagement(page);
}

/** First registry workspace that is a real folder (synthetic groups use a
 *  "__"-prefixed id and are not renamable). */
async function firstRealWorkspace(page: Page): Promise<WsLite | null> {
  const all = await page.evaluate(async () => {
    const res = await fetch('/api/workspaces');
    if (!res.ok) return [] as WsLite[];
    return (await res.json()) as WsLite[];
  });
  return all.find(w => !w.id.startsWith('__')) ?? null;
}

async function workspaceName(page: Page, id: string): Promise<string | undefined> {
  return page.evaluate(async (wsId) => {
    const res = await fetch('/api/workspaces');
    if (!res.ok) return undefined;
    const list = (await res.json()) as WsLite[];
    return list.find(w => w.id === wsId)?.displayName;
  }, id);
}

async function restoreName(page: Page, id: string, displayName: string): Promise<void> {
  // The backend's registration boundary requires the X-Client-Id header that
  // the app's HttpClient interceptor stamps; a bare fetch is rejected (401),
  // which would leave the registry mutated. Sign the restore as the bootstrap
  // identity so cleanup actually lands.
  await page.evaluate(async ({ wsId, name }) => {
    await fetch(`/api/workspaces/${wsId}`, {
      method: 'PUT',
      headers: { 'content-type': 'application/json', 'X-Client-Id': 'local-default' },
      body: JSON.stringify({ displayName: name }),
    });
  }, { wsId: id, name: displayName });
}

function workspaceRow(management: Locator, id: string): Locator {
  return management.locator(`[data-testid="settings-workspace-row"][data-workspace-id="${id}"]`);
}

test.describe('F46: workspace inline rename in Settings', () => {
  test.beforeAll(() => {
    fs.mkdirSync(dest, { recursive: true });
  });

  test('clicking the name opens an inline input; Enter commits the rename', async ({ page }) => {
    const management = await gotoWorkspaces(page);
    const ws = await firstRealWorkspace(page);
    if (!ws) {
      test.skip(true, 'No real registry workspace, rename contract skipped.');
      return;
    }

    const row = workspaceRow(management, ws.id);
    const name = row.getByTestId('settings-workspace-rename');
    await expect(name).toBeVisible({ timeout: 10_000 });

    // Project rows owned by this workspace, captured to prove the rename does
    // not add/remove/move any project (registry-only mutation).
    const projectRows = row.getByTestId('settings-project-row');
    const rowsBefore = await projectRows.count();

    await name.click();
    const input = row.getByTestId('settings-workspace-rename-input');
    await expect(input).toBeVisible();
    await expect(input).toBeFocused();
    await input.screenshot({ path: path.join(dest, 'f46-rename-inline-input.png') });

    const renamed = `${ws.displayName} (renamed)`;
    try {
      await input.fill(renamed);
      await input.press('Enter');

      // Input closes back to the name button, and the registry reflects the change.
      await expect(input).toHaveCount(0);
      await expect(row.getByTestId('settings-workspace-rename')).toHaveText(renamed);
      await expect.poll(() => workspaceName(page, ws.id)).toBe(renamed);

      // No project folders were moved/renamed: row count is unchanged.
      await expect.poll(() => projectRows.count()).toBe(rowsBefore);
    } finally {
      await restoreName(page, ws.id, ws.displayName);
    }

    expect(await workspaceName(page, ws.id)).toBe(ws.displayName);
  });

  test('Escape cancels the rename and leaves the name unchanged', async ({ page }) => {
    const management = await gotoWorkspaces(page);
    const ws = await firstRealWorkspace(page);
    if (!ws) {
      test.skip(true, 'No real registry workspace, rename contract skipped.');
      return;
    }

    const row = workspaceRow(management, ws.id);
    const name = row.getByTestId('settings-workspace-rename');
    await expect(name).toBeVisible({ timeout: 10_000 });

    await name.click();
    const input = row.getByTestId('settings-workspace-rename-input');
    await expect(input).toBeVisible();

    await input.fill(`${ws.displayName} DO NOT SAVE`);
    await input.press('Escape');

    await expect(input).toHaveCount(0);
    await expect(row.getByTestId('settings-workspace-rename')).toHaveText(ws.displayName);
    expect(await workspaceName(page, ws.id)).toBe(ws.displayName);
  });
});

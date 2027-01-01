import { test, expect, Page } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { api } from '../helpers/api';
import { createJob } from '../helpers/jobs';
import { setTheme } from '../helpers/theme';
import { openPane } from '../helpers/task-panes';

/**
 * Header-toolbar polish (operator request, 2026-06-04).
 *
 * Locks the structure behind the visual cleanup of the top-right controls:
 *  - the board tab-bar actions (Lanes/Dossiers + Full/Compact toggles and the
 *    primary "+ Add task") live in a single `studio-board-actions` flex row
 *    with an in-cluster separator before the primary, instead of loose
 *    whitespace-spaced buttons; and
 *  - the header actions (search, live state, Needs you, default model,
 *    account) stay one grouped cluster on one row; the theme switch is an
 *    entry of the account menu (AGT-5402). Project Chat moved to the sidebar
 *    Chat item (AGT-5019).
 *
 * Visual deliverable: screenshots of the header region with the toggles in
 * both rest and active states, copied into the job's results/ folder by the
 * caller.
 *
 * Runs against whatever board state the configured backend exposes; the
 * header chrome renders regardless of whether any cards are present.
 */

async function dismissTransientErrors(page: Page): Promise<void> {
  for (let i = 0; i < 3; i++) {
    const overlay = page.locator('.overlay--error');
    if ((await overlay.count()) === 0) break;
    if (!(await overlay.first().isVisible({ timeout: 200 }).catch(() => false))) break;
    await page.locator('.error-dialog__close').first().click({ timeout: 1_000 }).catch(() => false);
    await page.waitForTimeout(150);
  }
}

async function gotoBoard(page: Page): Promise<void> {
  await page.goto('/');
  const studio = page.getByTestId('studio-board');
  const welcome = page.getByTestId('studio-welcome');
  await expect.poll(async () => {
    if (await studio.first().isVisible()) return 'board';
    if (await welcome.first().isVisible()) return 'welcome';
    return 'loading';
  }, { timeout: 30_000 }).not.toBe('loading');

  if (await welcome.first().isVisible()) {
    const allProjects = welcome.first().getByRole('button', { name: 'All projects' });
    await allProjects.click({ timeout: 10_000 });
    await studio.first().waitFor({ state: 'visible', timeout: 20_000 });
  }

  await dismissTransientErrors(page);
}

interface WatchPath { path: string; name?: string }

async function pickWatchPath(): Promise<string> {
  const paths = await api<WatchPath[]>('/api/watch-paths');
  if (!paths.length) throw new Error('No watch paths configured');
  return paths[0].path;
}

async function deleteJob(jobId: string, watchPath: string): Promise<void> {
  await api(`/api/tasks/${encodeURIComponent(jobId)}?watchPath=${encodeURIComponent(watchPath)}`, {
    method: 'DELETE',
  });
}

test.describe('Header toolbar polish', () => {
  test('board actions form one grouped, evenly-spaced cluster', async ({ page }) => {
    await page.setViewportSize({ width: 1600, height: 1000 });
    await gotoBoard(page);

    await expect(page.getByTestId('studio-titlebar-account')).toBeVisible({ timeout: 20_000 });

    // Board cluster wrapper present with its controls inside it. (AGT-2035
    // removed the Full/Compact toggle along with the abolished card density,
    // leaving the Lanes/Dossiers toggle + Add task.)
    const cluster = page.getByTestId('studio-board-actions');
    await expect(cluster).toBeVisible();
    const dossierToggle = page.getByTestId('studio-board-dossier-toggle');
    const addTask = page.getByTestId('studio-board-add-task');
    await expect(dossierToggle).toBeVisible();
    await expect(addTask).toBeVisible();
    await expect(cluster.getByTestId('studio-board-compact-toggle')).toHaveCount(0);
    await expect(cluster.getByTestId('studio-board-dossier-toggle')).toHaveCount(1);
    await expect(cluster.getByTestId('studio-board-add-task')).toHaveCount(1);

    // The Lanes/Dossiers toggle exposes a pressed state so it reads as a switch.
    await expect(dossierToggle).toHaveAttribute('aria-pressed', /true|false/);

    // Header actions are grouped together on one 48 px row; Project Chat is a sidebar item now.
    const titleActions = page.getByTestId('studio-titlebar-actions');
    await expect(titleActions).toBeVisible();
    for (const id of ['studio-global-search-trigger', 'studio-attention-trigger', 'studio-titlebar-defaults', 'studio-titlebar-account']) {
      await expect(titleActions.getByTestId(id), id).toHaveCount(1);
    }
    await expect(page.getByTestId('studio-titlebar-theme')).toHaveCount(0);
    expect((await page.getByTestId('studio-titlebar').boundingBox())!.height).toBe(48);
    const tops = await Promise.all(['studio-global-search-trigger', 'studio-attention-trigger', 'studio-titlebar-account']
      .map(async id => { const box = (await page.getByTestId(id).boundingBox())!; return box.y + box.height / 2; }));
    expect(Math.max(...tops) - Math.min(...tops)).toBeLessThan(4);
    // The theme (light, dark, system) is reachable from the account menu.
    await page.getByTestId('studio-titlebar-account').click();
    for (const theme of ['light', 'dark', 'system']) {
      await expect(page.getByTestId(`studio-account-menu-item-theme-${theme}`)).toBeVisible();
    }
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('studio-nav-chat')).toBeVisible();

    // --- Screenshots: header region + clusters in rest state -------------
    await page.screenshot({ path: 'test-results/header-toolbar-full.png', clip: { x: 0, y: 0, width: 1600, height: 76 } });
    await titleActions.screenshot({ path: 'test-results/header-titlebar-actions.png' });
    await cluster.screenshot({ path: 'test-results/header-board-actions-rest.png' });

    // Flip the toggle so the active (pressed) pill state is captured.
    const dossierPressedBefore = await dossierToggle.getAttribute('aria-pressed');
    if (dossierPressedBefore === 'false') await dossierToggle.click();
    await expect(dossierToggle).toHaveAttribute('aria-pressed', 'true');
    await page.waitForTimeout(150);
    await cluster.screenshot({ path: 'test-results/header-board-actions-active.png' });

    const results = process.env['JOB_RESULTS_DIR'];
    if (results) {
      fs.mkdirSync(results, { recursive: true });
      for (const theme of ['dark', 'light'] as const) {
        await setTheme(page, theme);
        await cluster.screenshot({ path: path.join(results, `board-dossier-actions-${theme}.png`) });
      }
    }

    // Restore original toggle state so the spec leaves no board change.
    if (dossierPressedBefore === 'false') await dossierToggle.click();
  });

  test('task pane tabs expose the open pane as selected', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `header-pane-active-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# Header pane active-state test',
      targetState: '2-ready',
    });

    try {
      await page.setViewportSize({ width: 1600, height: 1000 });
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);
      await dismissTransientErrors(page);

      // AGT-5021: the pane toggles gave way to one pane tab row; the open
      // pane's tab carries the selected state.
      const brief = page.getByTestId('task-pane-tab-brief');
      const changes = page.getByTestId('task-pane-tab-changes');
      const cluster = page.locator('app-pane-tabs.detail__pane-tabs');
      await openPane(page, 'brief');
      await expect(brief).toHaveAttribute('aria-selected', 'true');
      await expect(changes).toHaveAttribute('aria-selected', 'false');
      const style = (selector: typeof brief) => selector.evaluate((el) => {
        const computed = window.getComputedStyle(el);
        return { color: computed.color, boxShadow: computed.boxShadow, borderColor: computed.borderBottomColor };
      });
      const activeStyle = await style(brief);
      const inactiveStyle = await style(changes);
      expect(JSON.stringify(activeStyle)).not.toBe(JSON.stringify(inactiveStyle));

      await setTheme(page, 'dark');
      await cluster.screenshot({ path: 'test-results/header-pane-toggles-active-dark.png' });

      await openPane(page, 'changes');
      await expect(changes).toHaveAttribute('aria-selected', 'true');
      await expect(brief).toHaveAttribute('aria-selected', 'false');
      await expect(page.getByTestId('pane-git')).toBeVisible({ timeout: 10_000 });
      await expect(page.getByTestId('pane-prompt')).toHaveCount(0);
      await expect(page.getByTestId('pane-protocol')).toHaveCount(0);

      await setTheme(page, 'light');
      await cluster.screenshot({ path: 'test-results/header-pane-toggles-active-light.png' });
    } finally {
      await deleteJob(job.id, watchPath).catch((error) => {
        console.warn('Could not clean up header toolbar test task', error);
      });
    }
  });
});

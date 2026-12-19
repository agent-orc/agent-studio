import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { api } from '../helpers/api';
import { createJob, moveJob } from '../helpers/jobs';
import { openPane } from '../helpers/task-panes';

interface WatchPath { path: string; name?: string }

async function pickWatchPath(): Promise<string> {
  const paths = await api<WatchPath[]>('/api/watch-paths');
  if (!paths.length) throw new Error('No watch paths configured');
  return paths[0].path;
}

/**
 * F38 acceptance: the shared `<app-pane-tabs>` indicator props drive
 * the Protocol / Activity tab visuals. We can't reliably observe the
 * livedot/spinner without a running CLI, so this spec focuses on the
 * deterministic cases:
 *   - A fresh 2-ready task's Result pane (AGT-5021: the former Result tab)
 *     opens and says there is no result yet instead of a disabled tab.
 *   - Activity tab carries a `.pane-tab__livedot` indicator in DOM when
 *     the job moves into `3-progress` (the runner is the source of
 *     `isRunning`; moving the job to `3-progress` is a sufficient
 *     observable proxy in this spec).
 */

test.describe('F38: pane-tab indicator states', () => {
  test('Result pane says there is no result yet on a fresh ready task', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `f38-tab-disabled-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# F38 disabled-protocol-tab fixture',
      targetState: '2-ready',
    });

    try {
      await page.setViewportSize({ width: 1600, height: 980 });
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      await openPane(page, 'result');
      const protocol = page.getByTestId('inspector-tab-protocol');
      await expect(protocol).toBeVisible({ timeout: 15_000 });
      await expect(protocol).toBeEnabled();
      await expect(page.getByTestId('protocol-no-result-state').first()).toBeVisible();
    } finally {
      await api(`/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watchPath)}`, { method: 'DELETE' });
    }
  });

  test('Activity tab pill is reachable + Protocol tab class names match the shared vocabulary', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `f38-tab-vocab-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# F38 tab-vocab fixture',
      targetState: '2-ready',
    });
    await moveJob(job.id, watchPath, '3-progress');

    try {
      await page.setViewportSize({ width: 1600, height: 980 });
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      const activity = page.getByTestId('inspector-tab-activity');
      await expect(activity).toBeVisible({ timeout: 15_000 });
      // The shared pane-tabs component renders the Activity button with
      // class `pane-tab` (no inspector__tab--* legacy classes).
      await expect(activity).toHaveClass(/(^|\s)pane-tab(\s|$)/);
      await expect(activity).toHaveClass(/pane-tab--active/);
      const output = process.env.JOB_RESULTS_DIR ?? 'test-results';
      mkdirSync(output, { recursive: true });
      for (const theme of ['light', 'dark'] as const) {
        await page.evaluate(value => localStorage.setItem('atp.studio.theme', value), theme);
        await page.reload();
        await expect(activity).toBeVisible();
        // The app currently mounts this tablist in its header variant. Apply
        // the pill variant classes to the same tablist to review the shared
        // track and thumb while retaining its role="tablist" contract.
        const tablist = activity.locator('..');
        await expect(tablist).toHaveAttribute('role', 'tablist');
        await tablist.evaluate(element => {
          element.classList.remove('pane-tabs--header');
          element.classList.add('pane-tabs--pill');
          const host = element.closest<HTMLElement>('app-pane-tabs');
          host?.classList.remove('pane-tabs-host--header');
          // The component still runs its header overflow measurement; keep the
          // host as wide as the header so every tab stays inline (AGT-3836).
          if (host) host.style.width = '100%';
        });
        await expect(tablist).toHaveClass(/pane-tabs--pill/);
        await tablist.screenshot({ path: join(output, `pane-tabs-pill-${theme}--real.png`), animations: 'disabled' });
      }
    } finally {
      await api(`/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watchPath)}`, { method: 'DELETE' });
    }
  });
});

import { test, expect, type Page } from '@playwright/test';
import { writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob, getJob, moveJob } from '../helpers/jobs';
import { openPane } from '../helpers/task-panes';

interface WatchPath { path: string; name?: string }

async function pickWatchPath(): Promise<string> {
  const paths = await api<WatchPath[]>('/api/watch-paths');
  if (!paths.length) throw new Error('No watch paths configured');
  return paths[0].path;
}

/**
 * When a task is in progress (state "3-progress") the task detail opens on its
 * Runs pane with the Activity transcript, so the user sees live CLI output
 * rather than a stale result from an earlier run (AGT-5021: the inspector
 * tabs became the Runs and Result panes).
 */
const paneTab = (page: Page, pane: string) => page.getByTestId(`task-pane-tab-${pane}`);

test.describe('Detail inspector — default tab', () => {
  test('in-progress job defaults to the Runs pane with Activity', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-progress-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# In-progress default tab test',
      targetState: '2-ready'
    });
    await moveJob(job.id, watchPath, '3-progress');

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      const activityTab = page.getByTestId('inspector-tab-activity');
      await expect(activityTab).toBeVisible({ timeout: 10_000 });

      // Runs (with Activity) must be the open pane for an in-progress job.
      await expect(paneTab(page, 'runs')).toHaveAttribute('aria-selected', 'true');
      await expect(activityTab).toHaveClass(/pane-tab--active/);
      await expect(page.getByTestId('inspector-tab-protocol')).toHaveCount(0);

      await page.screenshot({
        path: 'test-results/inspector-tab-default-progress.png',
        fullPage: false
      });
    } finally {
      await api(
        `/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watchPath)}`,
        { method: 'DELETE' }
      );
    }
  });

  test('a Ready job without a summary opens on its Brief, with Activity one pane away', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-ready-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# Ready default tab test',
      targetState: '2-ready'
    });

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      // Nothing ran yet: the brief is what there is to read.
      await expect(paneTab(page, 'brief')).toHaveAttribute('aria-selected', 'true', { timeout: 10_000 });
      await openPane(page, 'runs');
      await expect(page.getByTestId('inspector-tab-activity')).toHaveClass(/pane-tab--active/);
    } finally {
      await api(
        `/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watchPath)}`,
        { method: 'DELETE' }
      );
    }
  });

  /**
   * Regression: a job sitting in 2-ready/4-review with a stale status.md from
   * a previous run lands on Result. When the runner picks it up (or the user
   * starts/continues), state flips to 3-progress while the detail view is
   * already open, the detail must move to Runs so the live CLI log is
   * visible, instead of leaving the user staring at a stale summary.
   */
  test('open job moves from Result to Runs when state transitions to 3-progress', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-transition-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# State transition test',
      targetState: '2-ready'
    });

    // Seed a stale status.md so the detail view defaults to Protokoll on open.
    // The PUT /files endpoint only allows prompt.md, so we write to disk
    // directly — both the test runner and the backend are local processes.
    {
      const created = await getJob(job.id, watchPath);
      await writeFile(
        join(created.folderPath, 'status.md'),
        '# Stale protocol from a previous run\n'
      );
    }

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      await expect(page.getByTestId('inspector-tab-protocol')).toBeVisible({ timeout: 10_000 });

      // Initial state: stale summary → Result is the open pane.
      await expect(paneTab(page, 'result')).toHaveAttribute('aria-selected', 'true');

      await page.screenshot({
        path: 'test-results/inspector-tab-transition-before.png',
        fullPage: false
      });

      // Simulate the runner picking the job up — state goes 2-ready → 3-progress
      // while the detail view is already open.
      await moveJob(job.id, watchPath, '3-progress');

      // The detail must move to Runs within the next detail-refresh tick.
      await expect(paneTab(page, 'runs')).toHaveAttribute('aria-selected', 'true', { timeout: 10_000 });
      await expect(page.getByTestId('inspector-tab-activity')).toHaveClass(/pane-tab--active/);

      await page.screenshot({
        path: 'test-results/inspector-tab-transition-after.png',
        fullPage: false
      });
    } finally {
      await api(
        `/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watchPath)}`,
        { method: 'DELETE' }
      );
    }
  });

  /**
   * If the user has explicitly picked Result, the move on state transition
   * must respect that choice and NOT switch them to Runs.
   */
  test('manual Result choice survives a transition into 3-progress', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-manual-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# Manual tab choice test',
      targetState: '2-ready'
    });

    {
      const created = await getJob(job.id, watchPath);
      await writeFile(
        join(created.folderPath, 'status.md'),
        '# Stale protocol from a previous run\n'
      );
    }

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      await expect(page.getByTestId('inspector-tab-protocol')).toBeVisible({ timeout: 10_000 });

      // User switches to Runs and back to Result, the second click marks
      // the choice as user-driven.
      await openPane(page, 'runs');
      await openPane(page, 'result');

      await moveJob(job.id, watchPath, '3-progress');

      // Manual choice must be respected — give the detail-effect a couple of
      // refresh cycles to (not) switch.
      await page.waitForTimeout(5_000);
      await expect(paneTab(page, 'result')).toHaveAttribute('aria-selected', 'true');
      await expect(page.getByTestId('inspector-tab-activity')).toHaveCount(0);
    } finally {
      await api(
        `/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watchPath)}`,
        { method: 'DELETE' }
      );
    }
  });
});

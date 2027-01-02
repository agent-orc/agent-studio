import { test, expect, type Page } from '@playwright/test';
import { api } from '../helpers/api';
import { createJob, getJob, moveJob } from '../helpers/jobs';
import { openPane } from '../helpers/task-panes';

interface WatchPath { path: string; name?: string }

async function pickWatchPath(): Promise<string> {
  const paths = await api<WatchPath[]>('/api/watch-paths');
  if (!paths.length) throw new Error('No watch paths configured');
  return paths[0].path;
}

const paneTab = (page: Page, pane: string) => page.getByTestId(`task-pane-tab-${pane}`);

async function cleanReadyFixture(id: string, watchPath: string): Promise<void> {
  // The runner owns active tasks. Only unstarted fixtures can be deleted.
  const current = await getJob(id, watchPath);
  if (current.state === '2-ready') {
    await api(`/api/tasks/${encodeURIComponent(id)}?watchPath=${encodeURIComponent(watchPath)}`, { method: 'DELETE' });
  }
}

test.describe('Card tabs', () => {
  test('in-progress job opens Overview and can switch to Activity', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-progress-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# In-progress default tab test',
      fixture: false,
      targetState: '2-ready'
    });
    await moveJob(job.id, watchPath, '3-progress');

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      await expect(paneTab(page, 'overview')).toHaveAttribute('aria-selected', 'true');
      await openPane(page, 'activity');
      await expect(page.getByTestId('pane-protocol-header')).toContainText('Live protocol');

      await page.screenshot({
        path: 'test-results/inspector-tab-default-progress.png',
        fullPage: false
      });
    } finally {
      await cleanReadyFixture(job.id, watchPath);
    }
  });

  test('a Ready job without a summary opens Overview with Activity one tab away', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-ready-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# Ready default tab test',
      fixture: false,
      targetState: '2-ready'
    });

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      await expect(paneTab(page, 'overview')).toHaveAttribute('aria-selected', 'true', { timeout: 10_000 });
      await openPane(page, 'activity');
      await expect(page.getByTestId('pane-protocol-header')).toContainText('Live protocol');
    } finally {
      await cleanReadyFixture(job.id, watchPath);
    }
  });

  test('Overview stays selected when a runner picks up a Ready card', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-transition-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# State transition test',
      fixture: false,
      targetState: '2-ready'
    });

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      await expect(page.getByTestId('pane-protocol')).toBeVisible({ timeout: 10_000 });

      await expect(paneTab(page, 'overview')).toHaveAttribute('aria-selected', 'true');

      await page.screenshot({
        path: 'test-results/inspector-tab-transition-before.png',
        fullPage: false
      });

      await moveJob(job.id, watchPath, '3-progress');

      await expect(page.getByTestId('task-state')).toContainText(/in progress/i, { timeout: 15_000 });
      await expect(paneTab(page, 'overview')).toHaveAttribute('aria-selected', 'true');

      await page.screenshot({
        path: 'test-results/inspector-tab-transition-after.png',
        fullPage: false
      });
    } finally {
      await cleanReadyFixture(job.id, watchPath);
    }
  });

  test('a manually selected Brief stays selected through a transition to In Progress', async ({ page }) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `default-tab-manual-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      promptMarkdown: '# Manual tab choice test',
      fixture: false,
      targetState: '2-ready'
    });

    try {
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);

      await expect(page.getByTestId('pane-protocol')).toBeVisible({ timeout: 10_000 });

      await openPane(page, 'brief');
      await expect(paneTab(page, 'brief')).toHaveAttribute('aria-selected', 'true');
      await moveJob(job.id, watchPath, '3-progress');

      await expect(page.getByTestId('task-state')).toContainText(/in progress/i, { timeout: 15_000 });
      await expect(paneTab(page, 'brief')).toHaveAttribute('aria-selected', 'true');
      await expect(page.getByTestId('pane-prompt')).toBeVisible();
    } finally {
      await cleanReadyFixture(job.id, watchPath);
    }
  });
});

import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob, waitForJob } from '../helpers/jobs';

const stage = process.env['AGT_3531_STAGE'] === 'before' ? 'before' : 'after';
const output = process.env['JOB_RESULTS_DIR'] ?? 'test-results';
const statusMarkdown = '# Status\n\n- Result: Success\n\n## Overview\n\n- Problem: Detail tabs need to remain reachable.\n- Solution: Manual keyboard tabs and mobile scrolling.\n';

for (const width of [390, 1280] as const) {
  for (const theme of ['light', 'dark'] as const) {
    test(`detail tabs work at ${width} px in ${theme} theme`, async ({ page }) => {
      test.setTimeout(120_000);
      const paths = await api<{ path: string }[]>('/api/watch-paths');
      const watchPath = paths[0]?.path;
      if (!watchPath) throw new Error('No watch path configured');
      const job = await createJob({
        title: `detail-tabs-accessibility-${Date.now()}`,
        watchPath,
        promptMarkdown: '# Detail tabs accessibility fixture',
        targetState: '2-ready',
      });
      mkdirSync(output, { recursive: true });

      try {
        await waitForJob(job.id, watchPath, () => true);
        // The task API only permits prompt.md edits. Supply the result and
        // long decision summary through the browser response instead of
        // writing directly into the task workspace.
        await page.route(url => url.pathname.startsWith('/api/v1/projects/')
          && url.pathname.endsWith(`/tasks/${encodeURIComponent(job.id)}`), async route => {
          const response = await route.fetch();
          const detail = await response.json();
          await route.fulfill({ response, json: {
            ...detail,
            info: {
              ...detail.info,
              needsInput: {
                message: Array.from({ length: 14 }, (_, index) => `Decision context ${index + 1}: review the current task before choosing an answer.`).join('\n'),
                firstLine: 'Decision context 1: review the current task before choosing an answer.',
                runAttemptId: '1',
                salvageBranch: null,
                artifactPath: 'results/question.md',
              },
            },
            statusMarkdown,
          } });
        });
        await page.route(url => url.pathname.endsWith(`/tasks/${encodeURIComponent(job.id)}/details/documents`)
          && url.searchParams.get('name') === 'status', async route => {
          const response = await route.fetch();
          const document = await response.json();
          await route.fulfill({ response, json: {
            ...document,
            data: { ...document.data, markdown: statusMarkdown },
          } });
        });
        await page.setViewportSize({ width, height: 900 });
        await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
        const detailUrl = `/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`;
        // The index can briefly lag the core after fixture creation. Retry
        // the deep link if the welcome view wins that first restore race.
        await expect(async () => {
          await page.goto(detailUrl);
          await expect(page.getByTestId('task-pane-tab-brief')).toBeVisible({ timeout: 8_000 });
        }).toPass({ timeout: 45_000 });
        const row = page.getByRole('tablist', { name: 'Task panes' });
        const panel = page.getByTestId('detail-panes');
        const tabs = row.getByRole('tab');
        await expect(tabs).toHaveCount(10);
        await tabs.first().focus();
        for (const [key, index] of [['ArrowRight', 1], ['End', 9], ['ArrowLeft', 8], ['Home', 0]] as const) {
          await page.keyboard.press(key);
          await expect(tabs.nth(index)).toBeFocused();
          await page.keyboard.press('Enter');
          await expect(tabs.nth(index)).toHaveAttribute('aria-selected', 'true');
          await expect(panel).toHaveAttribute('aria-labelledby', (await tabs.nth(index).getAttribute('id'))!);
          await expect(tabs.nth(index)).toBeInViewport({ ratio: 0.9 });
          expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        }
        await page.screenshot({ path: join(output, `detail-tabs-${stage}-${width}-${theme}.png`), animations: 'disabled' });
      } finally {
        await api(`/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watchPath)}`, { method: 'DELETE' });
      }
    });
  }
}

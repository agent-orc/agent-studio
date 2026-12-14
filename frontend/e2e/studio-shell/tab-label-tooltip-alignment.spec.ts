import { expect, test } from '@playwright/test';
import path from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

const EMPTY_GROUPED = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
  failedPickup: [], review: [], autoReview: [], humanReview: [], escalated: [],
  codeNotComplete: [], completed: [], archive: [],
};

// AGT-5019: the view bar replaced the tab strip; it names the restored task by
// its public key and never shows the internal watch path.
test('restored task view hides its watch path in the view title in both themes', async ({ page }) => {
  await page.route('**/api/**', route => {
    const url = route.request().url();
    const body = url.includes('/api/v1/studio/board') ? EMPTY_GROUPED
      : url.includes('/api/v1/studio/runner/status') ? { projects: {} }
      : [];
    return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
  });
  await stubMockedStudioSession(page);
  await page.addInitScript(() => {
    const taskKey = 'C:\\Projects\\agent-taskboard-workspace\\projects\\agent-taskboard::ASS-1766';
    localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
      v: 1,
      tabs: [
        { kind: 'hub', projectName: 'Agent Software Studio', section: 'wiki' },
        { kind: 'task', taskKey },
      ],
      activeKey: `task:${taskKey}`,
    }));
  });

  await page.goto('/');
  // The deliberately skeletal API fixture can surface an unrelated global
  // error dialog while the restored view still renders correctly.
  await page.addStyleTag({ content: 'app-error-dialog { display: none !important; }' });
  const title = page.getByTestId('studio-view-title');
  await expect(title).toContainText('ASS-1766');
  await expect(title).not.toContainText('C:\\Projects');
  await expect(title).not.toContainText('::');

  const resultsDir = process.env.JOB_RESULTS_DIR;
  if (resultsDir) {
    for (const theme of ['light', 'dark'] as const) {
      await page.evaluate(value => document.documentElement.setAttribute('data-studio-theme', value), theme);
      await page.screenshot({ path: path.join(resultsDir, `view-title-${theme}.png`) });
    }
  }
});

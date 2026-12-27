import { test, expect } from '@playwright/test';
import * as path from 'node:path';
import { fullMocks, mockApp, PROJECT } from '../helpers/project-hub-mocks';
import { setTheme } from '../helpers/theme';

/** AGT-5439: a card with a running agent stays; the workspace section names it with the server's reason. */
const SOURCE = '/srv/tasks/website';
const TARGET = '/srv/tasks/other';
const message = 'WEB-1 has a running agent (run-7f3a). Stop the run or wait until it has ended, then change the project.';

const card = (id: string, key: string, state: string) => ({
  id, key, taskKey: `${SOURCE}::${id}`, title: `Card ${key}`, state, order: 1, agent: 'codex', cliType: 'codex',
  createdAt: '2026-10-01T00:00:00Z', lastActivity: '2026-10-01T00:00:00Z', // fixed-date: card fixture
  watchPath: SOURCE, projectName: PROJECT, folderPath: `${SOURCE}/${id}`, commits: [], tags: [], ownerClientId: 'local-default',
});

for (const viewport of [{ name: 'desktop', width: 1440, height: 900 }, { name: 'phone', width: 390, height: 844 }]) {
  test(`a refused workspace move names the card and the reason (${viewport.name})`, async ({ page }) => {
    const pageErrors: string[] = [];
    page.on('console', entry => { if (/TypeError/.test(entry.text())) pageErrors.push(entry.text()); });
    await page.setViewportSize({ width: 1440, height: 900 });
    await mockApp(page, fullMocks());
    await page.route('**/api/watch-paths**', route => route.fulfill({ json: [
      { name: PROJECT, path: SOURCE, rootPath: SOURCE }, { name: 'Other', path: TARGET, rootPath: TARGET },
    ] }));
    await page.route('**/api/v1/studio/board**', route => route.fulfill({ json: {
      backlog: [], preparation: [], orchestratorPrep: [], ready: [card('two', 'WEB-2', '2-ready')],
      progress: [card('one', 'WEB-1', '3-progress')], failedPickup: [], review: [], autoReview: [],
      humanReview: [], escalated: [], completed: [], archive: [],
    } }));
    // The shell and the cards beside this section read objects; the catch-all `[]` is no answer for them.
    await page.route(/\/api\/workspaces\/[^/]+(\/projects\/[^/]+)?\/quota$/, route => route.fulfill({ status: 503, json: {} }));
    await page.route('**/milestones**', route => route.fulfill({ json: { milestones: [], days: [], summary: { unreadCount: 0 } } }));
    await page.route('**/api/v1/management/retention/policy**', route => route.fulfill({ json: { rules: [], revision: 1 } }));
    await page.route('**/api/projects/*/snapshot**', route => route.fulfill({ json: {
      settings: { autoCommit: false, crashRecoveryEnabled: false, autoPushStrategy: 'off', runnerMode: 'manual' },
      runnerStatus: null, orchestratorLogTail: [], orchestratorSession: null, paths: { name: PROJECT, path: SOURCE, rootPath: SOURCE },
      reviewDecisionsPending: [], runnerPendingDecisions: [], queueHealth: null,
    } }));
    const targets: string[] = [];
    await page.route('**/api/tasks/*/change-project**', route => {
      targets.push(route.request().postDataJSON().targetWatchPath);
      return route.request().url().includes('/tasks/one/')
        ? route.fulfill({ status: 409, json: { error: 'live-run', message } })
        : route.fulfill({ status: 200, body: '' });
    });

    await page.goto(`/#/projects/${PROJECT.toLowerCase()}/settings/general`);
    await expect(page.getByTestId('project-detail-workspace')).toContainText('2 at the moment');
    await page.getByTestId('project-detail-workspace-select').selectOption(TARGET);
    await page.getByTestId('project-detail-workspace-save').click();
    await page.getByTestId('confirm-dialog-confirm').click();

    const error = page.getByTestId('project-detail-workspace-error');
    await expect(error).toHaveText(`Failed to move 1 of 2 jobs. ${message}`);
    expect(pageErrors).toEqual([]);
    expect(targets).toEqual([TARGET, TARGET]);
    await page.setViewportSize({ width: viewport.width, height: viewport.height });
    await expect(error).toBeVisible();
    expect(await error.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await error.scrollIntoViewIfNeeded();
      if (process.env.JOB_RESULTS_DIR)
        await page.screenshot({ path: path.join(process.env.JOB_RESULTS_DIR, `workspace-move-refused-${viewport.name}-${theme}.png`) });
    }
  });
}

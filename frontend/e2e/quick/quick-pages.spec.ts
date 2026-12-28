import { expect, test, type Page } from '@playwright/test';
import { join } from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { fullMocks, mockApp, PROJECT } from '../helpers/project-hub-mocks';
import { watchPage } from './page-rules.mjs';

const watchPath = '/srv/tasks/website';
const promptText = 'Move between search results with the arrow keys.';
const card = {
  id: 'WEB-36', key: 'WEB-36', displayKey: 'WEB-36', taskKey: `${watchPath}::WEB-36`,
  title: 'Improve keyboard navigation in search results', state: '2-ready', order: 1,
  watchPath, projectName: PROJECT, folderPath: `${watchPath}/2-ready/WEB-36`,
  agent: 'codex', cliType: 'codex', mode: 'coding', commits: [], tags: [],
  createdAt: new Date().toISOString(),
};

async function prepare(page: Page) {
  await mockApp(page, fullMocks());
  await page.route('**/healthz', route => route.fulfill({ json: { status: 'ok' } }));
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: watchPath, workspaces: true });
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  await page.route('**/api/usage/cockpit**', route => route.fulfill({ json: { clis: [], cost: null } }));
  await page.route('**/api/v1/studio/board**', route => route.fulfill({ json: {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [card], progress: [],
    failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
  } }));
  await page.route('**/api/tasks', route => route.fulfill({ json: [card] }));
  await page.route('**/api/tasks/WEB-36/core**', route => route.fulfill({ json: {
    ...card, state: 'ready', lane: card.state, kind: 'task', projectId: 'PROJ-001',
    enteredLaneAt: card.createdAt, coreVersion: '1', runtimeVersion: '1',
    pins: {}, actions: {}, blocking: { dependencies: [] }, runtime: { location: 'none' },
    prompt: { state: 'ready', text: promptText },
    statusSummary: { state: 'ready', text: 'Ready to start.' }, timeline: { state: 'ready', events: [] },
  } }));
  await page.route('**/api/v1/projects/*/tasks/WEB-36*', route => route.fulfill({ json: {
    info: card, promptMarkdown: promptText, statusMarkdown: '',
    log: [], promptHistory: [], reviewEvidence: [],
  } }));
}

for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
  for (const name of ['board', 'card', 'project']) {
    test(`${name} at ${viewport.width}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      const check = watchPage(page);
      await prepare(page);
      if (name === 'project') {
        await page.addInitScript(project => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
          v: 1, tabs: [{ kind: 'hub', projectName: project, section: 'deploy' }], activeKey: `hub:${project}`,
        })), PROJECT);
      }
      await page.goto('/?includeFixtures=true');
      if (name === 'project') {
        const project = page.getByTestId('project-deploy-area');
        await expect(project.getByText('Staging', { exact: true }).first()).toBeVisible();
      } else {
        const tile = page.getByTestId('task-card').filter({ hasText: card.title });
        await expect(tile).toBeInViewport();
        if (name === 'card') {
          await tile.getByRole('heading', { name: card.title }).click();
          await expect(page.getByText(promptText)).toBeInViewport();
        }
      }
      await page.screenshot({
        path: join(process.env.QUICK_OUTPUT_DIR!, 'pages', `${name}-${viewport.width}.png`),
        animations: 'disabled',
      });
      await check();
    });
  }
}

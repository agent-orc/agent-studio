import { test, expect, Page } from '@playwright/test';
import * as path from 'path';
import { noTests } from '../helpers/code-tab-fixture';
import { mockConnectedHub, stubMockedStudioSession } from '../helpers/mocked-shell';
import { openPane } from '../helpers/task-panes';

/**
 * Task-detail worktree isolation rule.
 *
 * The Git working tree is shared across the whole repository. When an
 * agent runs on the active task (the one in `3-progress`), its
 * uncommitted edits naturally show up in `git status`. The detail
 * surface for any OTHER task must not speak for those edits: the file
 * list of the Code tab and the `git diff` of the working tree belong to
 * whichever task is currently active.
 *
 * <list type="bullet">
 *   <item>A task in `5-human-review` while another task is the
 *     project's active job shows only its committed files; without a
 *     commit, the Code tab says why it lists nothing.</item>
 *   <item>The active task's Code tab shows the live working tree.</item>
 * </list>
 */

interface OutLine { timestamp: string; stream: string; text: string; }

interface JobCommitFixture {
  sha: string;
  shortSha: string;
  message: string;
  filesChanged: number;
  files: string[];
  at: string;
}

const PROJECT = 'fixture';
const WATCH_PATH = 'C:/fixtures/iso-repo';

function makeJobDetail(
  jobId: string,
  state: string,
  commits: JobCommitFixture[]
) {
  const newest = commits[commits.length - 1] ?? null;
  return {
    info: {
      id: jobId,
      jobKey: `${WATCH_PATH}::${jobId}`,
      title: `Fixture ${jobId}`,
      state,
      agent: 'claude',
      cliType: 'claude',
      model: 'claude-opus-4-7',
      watchPath: WATCH_PATH,
      projectName: PROJECT,
      folderPath: `${WATCH_PATH}/.orchestrator/jobs/${state}/${jobId}`,
      sessionName: '00000000-0000-0000-0000-000000000000',
      lastUsage: null,
      execution: null,
      order: 1,
      commit: newest,
      commits,
      ownerClientId: 'local-default'
    },
    promptMarkdown: `Pretend prompt for ${jobId}.`,
    statusMarkdown: '## Done\n\nWork accepted.\n',
    log: [] as OutLine[],
    promptHistory: [],
    contextUsage: null,
    reviewEvidence: [],
    summaryState: { status: 'finished', startedAt: null, finishedAt: null, errorMessage: null }
  };
}

async function installCommonRoutes(page: Page, opts: { activeJobId: string | null }) {
  await page.route('**/api/**', (route) => {
    route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }).catch(() => {});
  });
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: WATCH_PATH });
  await mockConnectedHub(page);
  await page.route('**/api/tasks', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }));
  await page.route('**/api/v1/studio/board**', (route) =>
    route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        preparation: [], orchestratorPrep: [],
        ready: [], progress: [], failedPickup: [],
        autoReview: [], humanReview: [], completed: [], archive: []
      })
    }));
  await page.route('**/api/watch-paths**', (route) =>
    route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify([{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }])
    }));
  await page.route('**/api/git/summary**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }));
  await page.route(/\/api\/git\/hygiene(\?|$)/, (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: '{}' }));
  await page.route('**/api/environment**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ isDev: false, devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false } }) }));
  await page.route('**/api/agent-rules**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }));
  await page.route('**/api/clients', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }));
  await page.route('**/api/cli/usage**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ items: [] }) }));
  await page.route('**/api/cli/quota**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ items: [] }) }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, (route) =>
    route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        projects: {
          [PROJECT]: {
            projectName: PROJECT,
            mode: 'manual',
            activeJobId: opts.activeJobId,
            activeExecution: null,
            queuedJobIds: []
          }
        }
      })
    }));
}

async function installJobRoutes(page: Page, jobId: string, detail: ReturnType<typeof makeJobDetail>, gitFiles: { path: string; status: string; added: number; removed: number }[]) {
  const idEsc = jobId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  await page.route(new RegExp(`/api/tasks/${idEsc}/output(\\?|$)`), (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/runs(\\?|$)`), (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ runs: [] }) }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/session-events(\\?|$)`), (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ events: [], sessionChain: [] }) }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/claude-session(\\?|$)`), (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: 'null' }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/git/status(\\?|$)`), (route) =>
    route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        isRepo: true,
        branch: 'main',
        filesChanged: gitFiles.length,
        totalAdded: gitFiles.reduce((acc, f) => acc + f.added, 0),
        totalRemoved: gitFiles.reduce((acc, f) => acc + f.removed, 0),
        files: gitFiles,
        error: null
      })
    }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/commit(\\?|$)`), (route) =>
    route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        commit: detail.info.commit,
        files: detail.info.commit ? detail.info.commit.files.map(p => ({ status: 'M', path: p, added: 1, removed: 0 })) : []
      })
    }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/tests(\\?|$)`), (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(noTests(detail.info.commit?.sha ?? '')) }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/commits/files(\\?|$)`), (route) =>
    route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        files: detail.info.commits.flatMap(c => c.files).map(p => ({ status: 'M', path: p, added: 1, removed: 0 }))
      })
    }));
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${idEsc}(\\?|$)`), (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(detail) }));
}

const RESULTS_DIR = process.env.JOB_RESULTS_DIR ?? '';

test.describe('Task-detail worktree isolation', () => {
  test.use({ serviceWorkers: 'block' });

  test('non-active task in 5-human-review shows its commit and none of the working files', async ({ page }) => {
    // Two tasks: the agent is currently editing on `active-task` (in
    // 3-progress); the operator opens the detail of `human-review-task`
    // (in 5-human-review). Both share the same dirty working tree
    // because the repo's tree is global.
    await installCommonRoutes(page, { activeJobId: 'active-task' });
    const reviewedDetail = makeJobDetail('human-review-task', '5-human-review', [
      { sha: 'aaaa1111aaaa1111aaaa1111aaaa1111aaaa1111', shortSha: 'aaaa111', message: 'feat: review evidence', filesChanged: 1, files: ['evidence.md'], at: '2026-05-09T10:00:00Z' }
    ]);
    const dirtyFiles = [
      { path: 'agent-edit-1.ts', status: 'M', added: 5, removed: 1 },
      { path: 'agent-edit-2.ts', status: 'M', added: 3, removed: 0 }
    ];
    await installJobRoutes(page, 'human-review-task', reviewedDetail, dirtyFiles);

    await page.goto(`/?job=${encodeURIComponent('human-review-task')}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
    await openPane(page, 'code');

    const files = page.getByTestId('git-tree-file');
    await expect(files).toHaveCount(1);
    await expect(files).toContainText('evidence.md');
    await expect(page.getByTestId('code-view-files')).toHaveText('Files 1');
    await expect(page.getByTestId('git-run-location')).toHaveCount(0);

    // The Delivery tab shows the recorded commit.
    await openPane(page, 'delivery');
    await expect(page.getByTestId('pane-git')).toHaveAttribute('data-active-job', 'false');
    await expect(page.getByTestId('git-commit-header')).toContainText('aaaa111');

    if (RESULTS_DIR) {
      await page.screenshot({ path: path.join(RESULTS_DIR, 'worktree-isolation-non-active.png'), fullPage: true });
    }
  });

  test('non-active task with no recorded commit says that its working files are not shown', async ({ page }) => {
    // The harder edge case: the reviewed task has no committed evidence
    // at all (auto-commit failed or the lane was reached manually). The
    // Code tab must NOT fall through to the worktree view; it must show
    // the reason so the operator sees that the dirty tree is not
    // their concern on this card.
    await installCommonRoutes(page, { activeJobId: 'active-task' });
    const reviewedDetail = makeJobDetail('lonely-task', '5-human-review', []);
    const dirtyFiles = [{ path: 'agent-edit.ts', status: 'M', added: 1, removed: 0 }];
    await installJobRoutes(page, 'lonely-task', reviewedDetail, dirtyFiles);

    await page.goto(`/?job=${encodeURIComponent('lonely-task')}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
    await openPane(page, 'code');

    await expect(page.getByTestId('code-notice')).toContainText('only for the card the agent works on');
    await expect(page.getByTestId('git-tree-file')).toHaveCount(0);
  });

  test('active task in 3-progress still shows the live working tree', async ({ page }) => {
    await installCommonRoutes(page, { activeJobId: 'active-task' });
    const activeDetail = makeJobDetail('active-task', '3-progress', []);
    const dirtyFiles = [
      { path: 'feature-a.ts', status: 'M', added: 7, removed: 2 },
      { path: 'feature-b.ts', status: 'A', added: 12, removed: 0 }
    ];
    await installJobRoutes(page, 'active-task', activeDetail, dirtyFiles);

    await page.goto(`/?job=${encodeURIComponent('active-task')}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
    await openPane(page, 'code');

    // Wait for the first git-status poll (5s default interval; 10s allowance).
    await expect(page.getByTestId('code-view-files')).toHaveText('Files 2', { timeout: 12_000 });
    await expect(page.getByTestId('git-tree-file')).toHaveText([/feature-a\.ts/, /feature-b\.ts/]);
    await expect(page.getByTestId('git-run-location')).toBeVisible();
    await expect(page.getByTestId('code-notice')).toHaveCount(0);
  });
});

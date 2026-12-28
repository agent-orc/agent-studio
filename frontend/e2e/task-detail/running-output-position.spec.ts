import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { openPane } from '../helpers/task-panes';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5642: the page of a running card asks only for the output lines after
 * the last one it has. The answers below never repeat a line, so the page can
 * show all of them only when it appends.
 */
const WATCH_PATH = '/fixtures/demo-app';
const JOB_ID = 'DEMO-7';
const RESULTS = process.env.JOB_RESULTS_DIR ?? 'test-results';

const json = (route: Route, body: unknown): Promise<void> =>
  route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
const line = (text: string) => ({ timestamp: new Date().toISOString(), stream: 'stdout', text });

async function installRoutes(page: Page): Promise<void> {
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { projectName: 'Demo App', storagePath: WATCH_PATH });
  await page.route('**/api/cli/quota**', route => json(route, { ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
    codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
  }));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: 'Demo App', path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/projects/*/workbenches**', route => json(route, {
    projectName: 'Demo App', includesHistory: true, count: 0, items: [],
  }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), route => json(route, {
    info: {
      id: JOB_ID, key: JOB_ID, taskKey: `${WATCH_PATH}::${JOB_ID}`, title: 'Running card', state: '3-progress',
      order: 1, agent: 'codex', cliType: 'codex', createdAt: new Date().toISOString(),
      lastActivity: new Date().toISOString(), watchPath: WATCH_PATH, projectName: 'Demo App',
      folderPath: `${WATCH_PATH}/${JOB_ID}`, ownerClientId: 'local-default', commits: [],
      execution: { jobId: JOB_ID, taskKey: `${WATCH_PATH}::${JOB_ID}`, processId: 1, status: 'running', startedAt: new Date().toISOString() },
    },
    promptMarkdown: 'Do the work.', statusMarkdown: '', log: [], promptHistory: [], reviewEvidence: [],
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/pipeline(?:\?.*)?$/, route => json(route, {
    pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
    execution: null, cost: null, config: {},
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/runs(?:\?.*)?$/, route => json(route, {
    runCount: 0, firstStartedAt: null, lastActivityAt: null, hasActiveRun: true, runs: [],
    promptEntries: [], refinements: [], runnerEvents: [], reviewAttemptEpoch: 0, reviewAttemptCycles: [],
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/session-events(?:\?.*)?$/, route => json(route, { events: [], sessionChain: [] }));
  await page.route(/\/api\/tasks\/[^/?]+\/code-review\/list(?:\?.*)?$/, route => json(route, { entries: [] }));
  await page.route(/\/api\/tasks\/[^/?]+\/plan(?:\?.*)?$/, route => json(route, {
    hasPlan: false, source: null, snapshotCount: 0, activeItemId: null, softEstimateMedian: null, items: [], unassignedSubActions: [],
  }));
}

test('a running card appends the later lines it asks for', async ({ page }) => {
  await installRoutes(page);
  const asked: (string | null)[] = [];
  await page.route(/\/api\/tasks\/[^/?]+\/output\?/, route => {
    const position = new URL(route.request().url()).searchParams.get('position');
    asked.push(position);
    if (position === 'start') return json(route, { startOver: true, position: 'p1', lines: [line('I read the first file.')] });
    return json(route, { startOver: false, position: 'p2', lines: position === 'p1' ? [line('I found the second cause.')] : [] });
  });

  await page.goto(`/?job=${JOB_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await openPane(page, 'runs');

  await expect(page.getByText('I found the second cause.').first()).toBeVisible();
  // Empty answers keep both lines on the page and never fetch the whole log again.
  await expect.poll(() => asked.filter(position => position === 'p2').length).toBeGreaterThan(1);
  await expect(page.getByText('I read the first file.').first()).toBeVisible();
  await expect(page.getByText('I found the second cause.').first()).toBeVisible();
  expect(asked.lastIndexOf('start')).toBeLessThan(asked.indexOf('p2'));

  await expect(page.getByTestId('error-dialog')).toHaveCount(0);
  mkdirSync(RESULTS, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(RESULTS, `running-output-position-${theme}--mocked.png`), animations: 'disabled' });
  }
});

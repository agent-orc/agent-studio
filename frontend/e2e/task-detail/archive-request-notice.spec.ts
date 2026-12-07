import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/**
 * AGT-4743 (Owner decision 06.12.2026). Archiving is routine for the operator
 * role, except when it would discard a delivery that is not in the
 * integration branch. Studio then records the operator's request on the card,
 * and the Owner confirms it on the card detail with one click, without a
 * terminal sign-in: an archive override that carries the operator's reason.
 */
const PROJECT = 'Demo App';
const WATCH_PATH = '/fixtures/demo-app';
const JOB_ID = 'DEMO-8';
const RESULTS = process.env.JOB_RESULTS_DIR ?? 'test-results';
const NOW = '2026-12-06T21:50:00.000Z';
const HIDE_DEV_DIALOG = 'app-error-dialog { display: none !important; }';
const REQUESTER = 'service-account:sa_ops';
const REASON = 'Owner asked to drop the abandoned calendar delivery.';

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

async function installRoutes(page: Page): Promise<void> {
  await page.clock.setFixedTime(new Date(NOW));
  await page.route('**:5039/update/status', route => json(route, { isRunning: false, behindBy: 0 }));
  await page.route('**/api/**', route => json(route, []));
  await page.route('**/hubs/v1/studio/negotiate**', route => json(route, {
    connectionId: 'archive-request', connectionToken: 'archive-request',
    negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (String(message).includes('"protocol"')) socket.send('{}\x1e');
    });
  });
  await page.route('**/api/cli/quota**', route => json(route, { at: NOW, ttlSeconds: 600, snapshots: [] }));
  await page.route('**/api/cli/usage**', route => json(route, { sessions: [] }));
  await page.route('**/api/usage/cockpit**', route => json(route, { workspaceId: null, clis: [], cost: null }));
  await page.route('**/api/v1/studio/auth/status', route => json(route, {
    profile: 'local', bootstrapRequired: false, authenticated: false, user: null,
  }));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
    codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
  }));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/clients', route => json(route, [
    { id: 'local-default', displayName: 'Local', kind: 'agent-instance' },
  ]));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), route => json(route, {
    info: {
      id: JOB_ID,
      taskKey: `${WATCH_PATH}::${JOB_ID}`,
      key: JOB_ID,
      title: 'Correct calendar timezone handling',
      state: '6-completed',
      order: 1,
      agent: 'codex',
      cliType: 'codex',
      createdAt: '2026-11-09T11:00:00.000Z',
      lastActivity: NOW,
      watchPath: WATCH_PATH,
      projectName: PROJECT,
      folderPath: `${WATCH_PATH}/${JOB_ID}`,
      ownerClientId: 'local-default',
      commits: [],
      archiveRequest: { requestedBy: REQUESTER, reason: REASON, requestedAt: NOW, integrationStatus: 'pending' },
    },
    promptMarkdown: 'Fix the calendar timezone handling.',
    statusMarkdown: '',
    log: [],
    promptHistory: [],
    reviewEvidence: [],
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/pipeline(?:\?.*)?$/, route => json(route, {
    pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
    execution: null, cost: null, config: {},
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/code-review\/list(?:\?.*)?$/, route => json(route, { entries: [] }));
  await page.route(/\/api\/tasks\/[^/?]+\/plan(?:\?.*)?$/, route => json(route, {
    hasPlan: false, source: null, snapshotCount: 0, activeItemId: null,
    softEstimateMedian: null, items: [], unassignedSubActions: [],
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/session-events(?:\?.*)?$/, route => json(route, {
    events: [], sessionChain: [], currentSessionId: null,
  }));
}

test('the Owner confirms an operator archive request on the card in one click', async ({ page }, testInfo) => {
  await installRoutes(page);
  const moves: unknown[] = [];
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}/move(\\?|$)`), route => {
    moves.push(route.request().postDataJSON());
    return json(route, { moved: true });
  });
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto(`/?job=${JOB_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await page.addStyleTag({ content: HIDE_DEV_DIALOG });
  await dismissDevErrorDialog(page);

  const notice = page.getByTestId('archive-request-notice');
  await expect(notice).toBeVisible();
  await expect(page.getByTestId('archive-request-reason')).toHaveText(`${REQUESTER} asks to archive this card: ${REASON}`);
  await expect(notice).toContainText('Its delivery is not in the integration branch (pending).');

  mkdirSync(RESULTS, { recursive: true });
  for (const width of [1280, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await dismissDevErrorDialog(page);
      await notice.scrollIntoViewIfNeeded();
      const path = join(RESULTS, `archive-request-notice-${width}-${theme}--mocked.png`);
      await notice.screenshot({ path, style: HIDE_DEV_DIALOG });
      await testInfo.attach(`Archive request ${width} ${theme}`, { path, contentType: 'image/png' });
      expect(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth)).toBe(false);
    }
  }

  await page.getByTestId('archive-request-confirm').click();
  await expect.poll(() => moves.length).toBe(1);
  expect(moves[0]).toEqual({ targetState: '7-archive', archiveOverride: true,
    reason: `Owner confirmed the archive request of ${REQUESTER}: ${REASON}` });
});

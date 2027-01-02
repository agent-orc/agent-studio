import { expect, test, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/**
 * AGT-5487: a card can be moved after the push of its delivery started. The
 * move succeeds, the server answers with one sentence, and the card detail
 * shows it until it is closed. An ordinary move shows nothing. A card that left
 * in time says so once in its timeline.
 */
const PROJECT = 'Demo App';
const WATCH_PATH = '/fixtures/demo-app';
const JOB_ID = 'DEMO-9';
const RESULTS = process.env.JOB_RESULTS_DIR ?? 'test-results';
const NOW = '2026-12-27T13:31:00.000Z';
const SENTENCE = 'This delivery is already being merged into develop. Moving the card does not stop it.';
const HIDE_DEV_DIALOG = 'app-error-dialog { display: none !important; }';

/** Page and console errors; every test ends by expecting none. */
function collectErrors(page: Page): string[] {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.text());
  });
  return errors;
}

async function capture(page: Page, name: string, visible: Locator, openOnPhone?: () => Promise<void>): Promise<void> {
  mkdirSync(RESULTS, { recursive: true });
  for (const width of [1280, 390]) {
    await page.setViewportSize({ width, height: 900 });
    if (width === 390) await openOnPhone?.();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await visible.scrollIntoViewIfNeeded();
      await expect(visible).toBeInViewport({ ratio: 1 });
      await page.screenshot({
        path: join(RESULTS, `${name}-${width}-${theme}--mocked.png`), style: HIDE_DEV_DIALOG, animations: 'disabled',
      });
      expect(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth)).toBe(false);
    }
  }
}

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

function boardCard(id: string, state: string) {
  return {
    id, taskKey: `${WATCH_PATH}::${id}`, key: id,
    title: 'Correct calendar timezone handling', state, order: 1,
    agent: 'codex', cliType: 'codex', createdAt: '2026-12-26T11:00:00.000Z', lastActivity: NOW,
    watchPath: WATCH_PATH, projectName: PROJECT, folderPath: `${WATCH_PATH}/${id}`,
    ownerClientId: 'local-default', commits: [],
  };
}

async function mockApi(page: Page, moveAnswer: { message: string } | null = null, timeline: unknown[] = []): Promise<unknown[]> {
  const moves: unknown[] = [];
  const card = boardCard(JOB_ID, '5-human-review');
  await page.clock.setFixedTime(new Date(NOW));
  await page.route('**:5039/update/status', route => json(route, { isRunning: false, behindBy: 0 }));
  await page.route('**/api/**', route => json(route, []));
  await page.route('**/hubs/v1/studio/negotiate**', route => json(route, {
    connectionId: 'merge-notice', connectionToken: 'merge-notice', negotiateVersion: 1,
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
    codeNotComplete: [], review: [], autoReview: [], humanReview: moves.length ? [] : [card],
    escalated: [], completed: [], archive: [],
  }));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/healthz', route => route.fulfill({ body: 'Healthy' }));
  await page.route('**/api/clients/*/telemetry**', route => json(route, { points: [], findings: [] }));
  await page.route('**/api/projects/*/workbenches**', route => json(route, { items: [] }));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/clients', route => json(route, [
    { id: 'local-default', displayName: 'Local', kind: 'agent-instance' },
  ]));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), route => json(route, {
    info: { ...card, state: moves.length ? '0-backlog' : card.state },
    promptMarkdown: 'Fix the calendar timezone handling.', statusMarkdown: '',
    log: [], promptHistory: [], reviewEvidence: [],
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
  await page.route(/\/api\/tasks\/[^/?]+\/runs(?:\?.*)?$/, route => json(route, {
    runCount: 0, firstStartedAt: null, lastActivityAt: null, hasActiveRun: false, runs: [],
    promptEntries: [], refinements: [], runnerEvents: [], reviewAttemptEpoch: 0, reviewAttemptCycles: [],
  }));
  await page.route(/\/api\/tasks\/[^/?]+\/session-events(?:\?.*)?$/, route => json(route, {
    events: [], sessionChain: [], currentSessionId: null,
  }));
  await page.route(new RegExp(`/api/tasks/${JOB_ID}/timeline(\\?|$)`), route => json(route, timeline));
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}/move(\\?|$)`), route => {
    moves.push(route.request().postDataJSON());
    return moveAnswer ? json(route, moveAnswer) : route.fulfill({ status: 200 });
  });
  await page.setViewportSize({ width: 1280, height: 900 });
  return moves;
}

async function openCard(page: Page, moveAnswer: { message: string } | null = null, timeline: unknown[] = []): Promise<unknown[]> {
  const moves = await mockApi(page, moveAnswer, timeline);
  await page.goto(`/?job=${JOB_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await page.addStyleTag({ content: HIDE_DEV_DIALOG });
  await dismissDevErrorDialog(page);
  return moves;
}

async function sendToBacklog(page: Page, moves: unknown[]): Promise<void> {
  await page.getByTestId('studio-triage-overflow-btn').click();
  await page.getByTestId('studio-triage-overflow-item-send-to-backlog').click();
  await expect.poll(() => moves.length).toBe(1);
}

test('the card detail says that a move does not stop a started merge', async ({ page }) => {
  const errors = collectErrors(page);
  const moves = await openCard(page, { message: SENTENCE });
  await sendToBacklog(page, moves);
  expect(moves[0]).toMatchObject({ targetState: '0-backlog' });

  const notice = page.getByTestId('notification-stack-bottom-right').getByTestId('notification-warning');
  await expect(notice.getByTestId('notification-message')).toHaveText(SENTENCE);
  await expect(notice).toContainText(JOB_ID);
  await capture(page, 'move-merge-notice', notice);

  await notice.getByTestId('notification-close').click();
  await expect(notice).toBeHidden();
  expect(errors).toEqual([]);
});

test('an ordinary move shows no notice', async ({ page }) => {
  const errors = collectErrors(page);
  await sendToBacklog(page, await openCard(page));
  const stack = page.getByTestId('notification-stack-bottom-right');
  await expect(stack).toContainText('Moved');
  await expect(page.getByTestId('notification-warning')).toHaveCount(0);
  await capture(page, 'move-ordinary', stack.getByTestId('notification-info'));
  expect(errors).toEqual([]);
});

test('the timeline names the move that took a delivery out of the queue', async ({ page }) => {
  const errors = collectErrors(page);
  const summary = 'The card moved from 4-auto-review to 5e-escalated before its delivery was merged. '
    + 'The delivery was not merged into develop.';
  await openCard(page, null, [
    { ts: '2026-12-27T13:20:31.000Z', kind: 'lane_changed', actor: 'human:local-default',
      summary: '4-auto-review → 5e-escalated', details: { from: '4-auto-review', to: '5e-escalated' } },
    { ts: '2026-12-27T13:20:32.000Z', kind: 'integration_withdrawn', actor: 'system', summary,
      details: { from: '4-auto-review', to: '5e-escalated', movedBy: 'human:local-default',
        integrationBranch: 'develop', stage: 'pre-human-review' } },
  ]);
  await page.getByTestId('task-pane-tab-activity').click();
  const timelineTab = page.getByRole('tab', { name: 'Timeline', exact: true });
  await timelineTab.click();

  const entry = page.getByTestId('timeline-event').filter({ hasText: 'Delivery not merged' });
  await expect(entry).toHaveCount(1);
  await expect(entry).toContainText(summary);
  await capture(page, 'timeline-delivery-withdrawn', entry, async () => {
    await page.getByTestId('task-pane-tab-activity').click();
    await timelineTab.click();
  });
  expect(errors).toEqual([]);
});

test('a bulk move names every card whose merge has started in one notice', async ({ page }) => {
  const errors = collectErrors(page);
  await mockApi(page);
  const cards = ['DEMO-1', 'DEMO-2', 'DEMO-3', 'DEMO-4', 'DEMO-5'].map(id => ({
    ...boardCard(id, '5e-escalated'),
    parkedBlocker: {
      blockerType: 'stall-intervention', parkedAt: NOW, reason: '[stall-intervention] escalated', lastEvaluatedAt: null,
      detail: '', lane: '5e-escalated', decision: null, needsInputFile: null, evaluationAgeSeconds: null,
      evaluationStale: true, requiresDecisionCard: false,
    },
  }));
  // Without a project the app opens the first-run checklist instead of the board.
  const projects = [{
    id: 'PROJ-DEMO', displayName: PROJECT, shortCode: 'DEMO', workspaceId: 'WS-DEMO', color: null, cliDefault: null,
    modelDefault: null, sortOrder: 0, storageLocation: WATCH_PATH, archived: false, createdAt: NOW, urls: [],
  }];
  await page.route(/\/api\/v1\/projects(\?|$)/, route => json(route, projects));
  await page.route(/\/api\/v1\/workspaces(\?|$)/, route => json(route, [
    { id: 'WS-DEMO', displayName: 'Workspace', sortOrder: 0, isDefault: true, color: null, createdAt: NOW, projects },
  ]));
  await page.route('**/api/tasks/archive**', route => json(route, { items: [], total: 0, offset: 0, limit: 50 }));
  await page.route('**/api/workspaces/*/quota/admission**', route => json(route, {
    workspaceId: 'WS-DEMO', projects: [], workspace: {
      projectId: null, project: null, status: 'ok', message: null, overrideActive: false, codingAllowed: true,
      hostingAllowed: true, limited: false,
    },
  }));
  await page.route('**/api/runner/orchestrator-feed**', route => json(route, { entries: [] }));
  await page.route('**/api/projects/*/milestones**', route => json(route, {
    milestones: [], days: [], summary: {
      unreadCount: 0, openCourseCorrections: [], autonomyShare: null, teamMemberDecisions: 0, ownerDecisions: 0,
      codeChangeByArea: [],
    },
  }));
  await page.route('**/api/v1/management/credential-inventory**', route => json(route, { items: [] }));
  let moved = false;
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], progress: [], failedPickup: [], codeNotComplete: [],
    review: [], autoReview: [], humanReview: [], completed: [], archive: [],
    ready: moved ? cards.map(card => ({ ...card, state: '2-ready', parkedBlocker: null })) : [],
    escalated: moved ? [] : cards,
  }));
  await page.route('**/api/tasks/batch-move**', route => {
    moved = true;
    return json(route, {
      id: 'batch-1', status: 'completed', total: 5, completed: 5, succeeded: 5, failed: 0, message: null, metrics: {},
      results: cards.map((card, index) => ({
        index, jobId: card.id, status: 'moved', message: index < 3 ? SENTENCE : null, durationMs: 1,
      })),
      createdAt: NOW, startedAt: NOW, finishedAt: NOW,
    });
  });
  await page.addInitScript(() => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
    v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
  })));
  await page.goto('/');

  await page.getByTestId('bulk-action-reissue-escalated').click();
  await page.getByTestId('confirm-dialog-confirm').click();
  const notice = page.getByTestId('notification-warning');
  await expect(notice).toHaveCount(1);
  await expect(notice).toContainText('Applies to 3 cards');
  await expect(notice).toContainText(SENTENCE);
  await expect(notice.getByRole('listitem')).toHaveText(['DEMO-1, DEMO-2, DEMO-3']);
  await capture(page, 'bulk-move-merge-notice', notice);
  expect(errors).toEqual([]);
});

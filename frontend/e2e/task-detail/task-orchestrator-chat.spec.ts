import { expect, test, type Page, type Request, type Route, type TestInfo } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import * as path from 'node:path';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';
import { installStreamedTurnBridge } from '../helpers/streamed-chat-turns';

const TASK_ID = 'task-orchestrator-chat-fixture';
const TASK_KEY = 'AGT-2577';
const PROJECT = 'Agent Studio';
const WATCH_PATH = '/tmp/task-orchestrator-chat';
const CONTEXT_KEY = `task:${PROJECT}/${TASK_KEY}`;

interface ChatTurn {
  id: string;
  ts: string;
  role: 'user' | 'orchestrator';
  text: string;
  contextReceipt?: {
    scope: 'task';
    contextKey: string;
    taskKey: string;
    includedBlocks: string[];
    capturedAt: string;
  };
  proposals?: Record<string, unknown>[];
}

const TASK_INFO = {
  id: TASK_ID,
  taskKey: `${WATCH_PATH}::${TASK_ID}`,
  key: TASK_KEY,
  displayKey: TASK_KEY,
  title: 'Keep task conversations in the Orchestrator side sheet',
  state: '2-ready',
  order: 1,
  agent: 'codex',
  cliType: 'codex',
  model: null,
  createdAt: '2026-08-10T12:00:00Z',
  lastActivity: '2026-08-10T12:00:00Z',
  watchPath: WATCH_PATH,
  projectName: PROJECT,
  folderPath: `${WATCH_PATH}/2-ready/${TASK_ID}`,
  sessionName: null,
  useOwnSession: null,
  lastUsage: null,
  execution: null,
  commit: null,
  commits: [],
  ownerClientId: 'local-default',
};

const TASK_DETAIL = {
  info: TASK_INFO,
  promptMarkdown: '# Orchestrator task context fixture\n\nKeep the Activity transcript unchanged.',
  statusMarkdown: null,
  log: [],
  promptHistory: [],
  titleHistory: [],
  contextUsage: null,
  reviewEvidence: [],
  summaryState: null,
};

const EMPTY_GROUPED = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [TASK_INFO],
  progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [],
  humanReview: [], escalated: [], completed: [], archive: [],
};

const evidenceDir = path.join(
  process.env.JOB_RESULTS_DIR?.trim() || path.resolve('test-results'),
  'task-orchestrator-chat',
);

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify(body),
  });
}

async function installRoutes(
  page: Page,
  chatPosts: { url: string; body: Record<string, unknown> }[],
  seed: ChatTurn[] = [],
  proposalCalls: string[] = [],
): Promise<void> {
  const turns: ChatTurn[] = [...seed];
  await page.route('**/api/**', async route => {
    const request = route.request();
    const pathname = decodeURIComponent(new URL(request.url()).pathname);

    // CH-7: approve, reject and undo of one chat proposal.
    const decision = /\/api\/runner\/task:[^/]+\/[^/]+\/orchestrator-chat\/proposals\/([^/]+)\/(approve|reject|undo)$/
      .exec(pathname);
    if (decision && request.method() === 'POST') {
      const [, proposalId, verb] = decision;
      proposalCalls.push(`${verb}:${proposalId}`);
      const now = new Date().toISOString();
      for (const turn of turns) {
        turn.proposals = turn.proposals?.map(item => item['id'] !== proposalId ? item
          : verb === 'approve' ? { ...item, status: 'executed', finishedAt: now,
            resultKey: item['kind'] === 'card.create' ? 'AGT-2601' : TASK_KEY,
            resultId: item['kind'] === 'card.create' ? 'chat-drafted-card' : TASK_ID }
          : verb === 'reject' ? { ...item, status: 'rejected', finishedAt: now }
          : { ...item, undoneAt: now });
      }
      const proposal = turns.flatMap(turn => turn.proposals ?? []).find(item => item['id'] === proposalId) ?? null;
      return json(route, { contextKey: CONTEXT_KEY, proposal });
    }

    if (/\/api\/runner\/task:[^/]+\/[^/]+\/orchestrator-chat$/.test(pathname)) {
      if (request.method() === 'GET') return json(route, { project: PROJECT, turns });

      const body = request.postDataJSON() as Record<string, unknown>;
      chatPosts.push({ url: request.url(), body });
      const now = new Date().toISOString();
      const userTurn: ChatTurn = {
        id: `user-${Date.now()}`,
        ts: now,
        role: 'user',
        text: String(body['text']),
      };
      const reply: ChatTurn = {
        id: `reply-${Date.now()}`,
        ts: now,
        role: 'orchestrator',
        text: `This answer is scoped to ${TASK_KEY}. The task agent remains unchanged.`,
        contextReceipt: {
          scope: 'task',
          contextKey: CONTEXT_KEY,
          taskKey: TASK_KEY,
          includedBlocks: ['navigation', 'task metadata', 'task prompt', 'task status'],
          capturedAt: now,
        },
      };
      turns.push(userTurn, reply);
      return json(route, { project: PROJECT, reply });
    }
    if (pathname === '/api/v1/studio/auth/status') {
      return json(route, { profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
    }
    if (pathname === '/api/watch-paths') {
      return json(route, [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH }]);
    }
    if (pathname === '/api/v1/studio/board') return json(route, EMPTY_GROUPED);
    if (pathname === '/api/tasks/archive') return json(route, { items: [], total: 0 });
    if (pathname === '/api/tasks/reference-status') return json(route, { items: [] });
    if (/^\/api\/v1\/projects\/[^/]+\/tasks\/([^/]+)$/.exec(pathname)?.[1] === TASK_ID) return json(route, TASK_DETAIL);
    if (/\/api\/tasks\/[^/]+\/pipeline$/.test(pathname)) {
      return json(route, {
        pipeline: {
          id: 'fixture', displayName: 'Fixture', version: 1,
          pre: [], core: [], post: [], allSteps: [],
        },
        execution: null,
        cost: { steps: [], totalTokens: 0, totalCostUsd: 0, anyModelUnknown: false },
        config: {},
      });
    }
    if (/\/api\/tasks\/[^/]+\/plan$/.test(pathname)) {
      return json(route, {
        hasPlan: false, source: null, snapshotCount: 0, activeItemId: null,
        softEstimateMedian: null, items: [], unassignedSubActions: [],
      });
    }
    if (/\/api\/tasks\/[^/]+\/agent-work-summary$/.test(pathname)) {
      return json(route, { calls: 0, toolCalls: 0, toolCounts: [], recovered: false });
    }
    if (/\/api\/tasks\/[^/]+\/runs$/.test(pathname)) return json(route, { runs: [] });
    if (/\/api\/tasks\/[^/]+\/session-events$/.test(pathname)) {
      return json(route, { events: [], sessionChain: [] });
    }
    if (pathname === '/api/v1/studio/runner/status') return json(route, { projects: {} });
    if (pathname === '/api/runner/global') return json(route, { mode: 'paused', activeProjects: [] });
    if (pathname === '/api/crash-recovery/pending') return json(route, { pending: [] });
    if (pathname === '/api/cli/quota') return json(route, { snapshots: [], ttlSeconds: 600 });
    if (pathname === '/api/environment') return json(route, { isDev: false, devTools: {} });
    if (pathname === '/api/v1/studio/orchestrator/sessions') return json(route, { sessions: [] });
    if (pathname === `/api/v1/studio/orchestrator/context/${CONTEXT_KEY}`) {
      return json(route, {
        contextKey: CONTEXT_KEY,
        capturedAt: '2026-08-11T10:00:00Z',
        digest: `${TASK_KEY} task context`,
        sources: [],
      });
    }
    if (/\/api\/projects\/[^/]+\/dossier-item-references$/.test(pathname)) {
      return json(route, { prefixes: {}, dossiers: [] });
    }
    if (/\/api\/projects\/[^/]+\/workbenches$/.test(pathname)) {
      return json(route, { items: [] });
    }
    if (/\/api\/cli\/[^/]+\/models$/.test(pathname)) {
      return json(route, { models: [], source: 'task-context-sidesheet-e2e' });
    }
    return json(route, []);
  });
  await installStreamedTurnBridge(page);
}

async function captureWorkspace(page: Page, testInfo: TestInfo, name: string): Promise<void> {
  mkdirSync(evidenceDir, { recursive: true });
  const screenshot = await page.screenshot({
    path: path.join(evidenceDir, `${name}--mocked.png`),
    fullPage: false,
  });
  await testInfo.attach(`${name}--mocked.png`, {
    body: screenshot,
    contentType: 'image/png',
  });
}

test('Task detail uses the Orchestrator side sheet for task context without a Chat tab', async (
  { page },
  testInfo,
) => {
  const chatPosts: { url: string; body: Record<string, unknown> }[] = [];
  const taskAgentMutations: string[] = [];
  await installRoutes(page, chatPosts);
  page.on('request', (request: Request) => {
    if (request.method() === 'GET') return;
    const pathname = new URL(request.url()).pathname;
    if (/\/(?:start|stop|continue)$/.test(pathname)) taskAgentMutations.push(pathname);
  });

  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto(`/?job=${TASK_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);

  const activityTab = page.getByTestId('inspector-tab-activity');
  await expect(activityTab).toBeVisible({ timeout: 15_000 });
  await expect(page.getByTestId('inspector-tab-chat')).toHaveCount(0);
  await expect(page.getByTestId('inspector-tab-task')).toBeVisible();
  await expect(page.getByTestId('inspector-tab-protocol')).toBeVisible();
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('activity-chat-compose')).toBeVisible();

  const transcriptRequest = page.waitForRequest(request =>
    request.method() === 'GET'
    && /\/api\/runner\/task:[^/]+\/[^/]+\/orchestrator-chat$/.test(
      decodeURIComponent(new URL(request.url()).pathname),
    ),
  );
  await page.getByTestId('studio-nav-chat').click();
  const openedRequest = await transcriptRequest;
  expect(decodeURIComponent(openedRequest.url())).toContain(CONTEXT_KEY);

  const sideSheet = page.getByTestId('orch-side-sheet');
  await expect(sideSheet).toBeVisible();
  await expect(sideSheet.getByTestId('orch-panel-context-type')).toHaveText('Task');
  await expect(sideSheet.getByTestId('orch-panel-context-name')).toContainText(TASK_KEY);
  await expect(sideSheet.getByTestId('orch-task-context-note')).toContainText(
    `Questions automatically refer to ${TASK_KEY}.`,
  );
  await expect(sideSheet.getByTestId('orch-task-context-note')).toContainText(
    'Answers only propose actions; the task agent continues only after you approve.',
  );
  await expect(page.getByTestId('activity-chat-compose')).toBeVisible();

  await sideSheet.getByTestId('chat-input').fill('What is the current verification status?');
  await sideSheet.getByTestId('chat-send').click();
  await expect.poll(() => chatPosts.length).toBe(1);
  await expect(sideSheet).toContainText(`This answer is scoped to ${TASK_KEY}.`);

  const requestBody = chatPosts[0].body;
  expect(requestBody['navigationContext']).toMatchObject({
    currentPage: 'task-detail',
    currentTaskId: TASK_ID,
    currentTaskKey: TASK_KEY,
    observedSurface: 'Agent Studio Orchestrator chat',
  });
  expect(requestBody['contextEnvelope']).toMatchObject({
    scope: { kind: 'task', contextKey: CONTEXT_KEY, projectId: PROJECT, taskKey: TASK_KEY },
    activeSurface: { kind: 'task', taskKey: TASK_KEY },
  });
  expect(taskAgentMutations).toEqual([]);
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);

  await setTheme(page, 'light');
  await captureWorkspace(page, testInfo, 'task-context-sidesheet-light');
  await setTheme(page, 'dark');
  await captureWorkspace(page, testInfo, 'task-context-sidesheet-dark');
});

const PROPOSAL_REPLY: ChatTurn = {
  id: 'reply-proposals',
  ts: '2026-12-14T10:00:00Z',
  role: 'orchestrator',
  text: `${TASK_KEY} has its review notes answered. I propose two actions.`,
  proposals: [
    {
      id: 'reply-proposals-1', contextKey: CONTEXT_KEY, project: PROJECT, turnId: 'reply-proposals',
      origin: 'model', kind: 'card.continue',
      args: { card: TASK_KEY, prompt: 'Apply the review notes and rerun the focused tests.' },
      rationale: 'The review notes are answered and the card is in 2-ready.',
      effect: `Continues ${TASK_KEY} "Keep task conversations in the Orchestrator side sheet" (2-ready) with the follow-up "Apply the review notes and rerun the focused tests.". This can start a run.`,
      requiresApproval: true, undoable: false, status: 'proposed', createdAt: '2026-12-14T10:00:00Z',
    },
    {
      id: 'reply-proposals-2', contextKey: CONTEXT_KEY, project: PROJECT, turnId: 'reply-proposals',
      origin: 'model', kind: 'card.create',
      args: { title: 'Document the chat action allow-list' },
      rationale: 'The allow-list is not described in the operator guide yet.',
      effect: `Creates card "Document the chat action allow-list" in 0-backlog of ${PROJECT}.`,
      requiresApproval: false, undoable: true, status: 'proposed', createdAt: '2026-12-14T10:00:00Z',
    },
    {
      id: 'reply-proposals-3', contextKey: CONTEXT_KEY, project: PROJECT, turnId: 'reply-proposals',
      origin: 'model', kind: 'card.move', args: { card: TASK_KEY, lane: '6-completed' },
      rationale: 'The card text says it is done.', effect: '', requiresApproval: true, undoable: false,
      status: 'failed', createdAt: '2026-12-14T10:00:00Z',
      error: 'A chat proposal cannot move a card to 6-completed. Acceptance stays a Human Review decision.',
    },
  ],
};

test('Chat proposals: continue waits for Approve, a Backlog draft runs on one click with Undo (CH-7)', async (
  { page },
  testInfo,
) => {
  const proposalCalls: string[] = [];
  const taskAgentMutations: string[] = [];
  await installRoutes(page, [], [PROPOSAL_REPLY], proposalCalls);
  page.on('request', (request: Request) => {
    if (request.method() === 'GET') return;
    const pathname = new URL(request.url()).pathname;
    if (/\/api\/(?:v1\/projects\/[^/]+\/)?tasks\/[^/]+\/(?:start|stop|continue|move)$/.test(pathname)
      || /\/api\/tasks\/?$/.test(pathname)) taskAgentMutations.push(pathname);
  });

  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto(`/?job=${TASK_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await expect(page.getByTestId('inspector-tab-activity')).toBeVisible({ timeout: 15_000 });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('activity-chat-compose')).toBeVisible();
  await dismissDevErrorDialog(page);
  await page.getByTestId('studio-nav-chat').click();

  const sheet = page.getByTestId('orch-side-sheet');
  const proposals = sheet.getByTestId('orch-chat-proposals');
  await expect(proposals).toBeVisible();
  const continueBlock = sheet.getByTestId('orch-chat-proposal-reply-proposals-1');
  await expect(continueBlock.getByTestId('orch-chat-proposal-effect')).toContainText('This can start a run.');
  await expect(continueBlock).toContainText('Needs approval');
  const draft = sheet.getByTestId('orch-chat-proposal-reply-proposals-2');
  await expect(draft).toContainText('Create card: Document the chat action allow-list');
  await expect(draft.getByTestId('orch-chat-proposal-effect')).toHaveCount(0);
  await expect(sheet.getByTestId('orch-chat-proposal-reply-proposals-3')).toContainText('cannot move a card to 6-completed');
  await expect(sheet.getByTestId('orch-chat-proposal-approve-reply-proposals-3')).toHaveCount(0);
  expect(proposalCalls).toEqual([]);

  await setTheme(page, 'light');
  await captureWorkspace(page, testInfo, 'chat-proposals-light');
  await setTheme(page, 'dark');
  await captureWorkspace(page, testInfo, 'chat-proposals-dark');

  const click = (testId: string) => sheet.getByTestId(testId).click();
  await click('orch-chat-proposal-approve-reply-proposals-2');
  await expect(draft).toContainText('Done: AGT-2601');
  await expect(sheet.getByTestId('orch-chat-proposal-undo-reply-proposals-2')).toBeVisible();
  await click('orch-chat-proposal-approve-reply-proposals-1');
  await expect(continueBlock).toContainText(`Done: ${TASK_KEY}`);
  await click('orch-chat-proposal-undo-reply-proposals-2');
  await expect(draft).toContainText('Undone');

  expect(proposalCalls).toEqual(['approve:reply-proposals-2', 'approve:reply-proposals-1', 'undo:reply-proposals-2']);
  // The browser never calls a board route itself; the Studio executes approved proposals.
  expect(taskAgentMutations).toEqual([]);
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
  await setTheme(page, 'dark');
  await captureWorkspace(page, testInfo, 'chat-proposals-executed-dark');
});

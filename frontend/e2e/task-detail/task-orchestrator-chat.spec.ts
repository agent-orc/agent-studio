import { expect, test, type Page, type Request, type Route, type TestInfo } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import * as path from 'node:path';
import { openPane } from '../helpers/task-panes';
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

    if (/\/orchestrator-chat\/recipient$/.test(pathname)) return json(route, { recipient: null, reason: 'studio', candidates: [], unavailable: [] });
    if (/\/orchestrator-chat\/follow-ups$/.test(pathname)) return json(route, { items: [], runningTurnId: null });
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
    if (/\/milestones$/.test(pathname)) return route.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
    if (/\/workbenches\/[^/]+$/.test(pathname)) {
      const id = pathname.split('/').at(-1);
      return json(route, { workbench: { id, title: 'Export retention options', key: 'AS-W31', entryPath: `docs/workbenches/${id}/index.html`,
        valid: true, error: null, sourceTaskKeys: [], relatedTaskKeys: [] },
        html: '<h1>Export retention options</h1>', branch: 'main', revision: '1234567890abcdef', workingTreeModified: false, fingerprint: 'a'.repeat(64) });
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

  const transcriptRequest = page.waitForRequest(request =>
    request.method() === 'GET'
    && /\/api\/runner\/task:[^/]+\/[^/]+\/orchestrator-chat$/.test(
      decodeURIComponent(new URL(request.url()).pathname),
    ),
  );
  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto(`/?job=${TASK_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);

  await openPane(page, 'activity');
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('activity-chat-compose')).toBeVisible();

  const openedRequest = await transcriptRequest;
  expect(decodeURIComponent(openedRequest.url())).toContain(CONTEXT_KEY);

  const sideSheet = page.getByTestId('orch-side-sheet');
  await expect(sideSheet).toBeVisible();
  await expect(sideSheet.getByTestId('orch-panel-card')).toContainText(TASK_KEY);
  await expect(sideSheet.getByTestId('orch-task-context-note')).toHaveCount(0);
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
    observedSurface: 'Task',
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
  await openPane(page, 'activity');
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('activity-chat-compose')).toBeVisible();
  await dismissDevErrorDialog(page);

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

const DRAFT_PAGE = '# Export retention options\n\n| Option | Keeps | Cost |\n|---|---|---|\n| A | 30 days | low |\n| B | 1 year | medium |\n';

function documentProposal(id: string, overrides: Record<string, unknown>): Record<string, unknown> {
  return {
    id, contextKey: CONTEXT_KEY, project: PROJECT, turnId: 'reply-documents', origin: 'model',
    rationale: '', effect: '', requiresApproval: true, undoable: false, status: 'proposed',
    createdAt: '2026-12-14T11:00:00Z', ...overrides,
  };
}

test('Chat documents: a Draft opens inline, Undo removes it, Publish and Move wait for Approve (CH-8)', async (
  { page },
  testInfo,
) => {
  const documentsReply: ChatTurn = {
    id: 'reply-documents',
    ts: '2026-12-14T11:00:00Z',
    role: 'orchestrator',
    text: 'I wrote the retention options up as two Draft documents.',
    proposals: [
      documentProposal('reply-documents-1', {
        kind: 'document.create', requiresApproval: false, undoable: true,
        args: { title: 'Export retention options', body: DRAFT_PAGE },
        rationale: 'You asked for a comparison.',
        effect: `Creates the Draft document "Export retention options" in ${PROJECT}.`,
      }),
      documentProposal('reply-documents-2', {
        kind: 'document.create', requiresApproval: false, undoable: true,
        args: { title: 'Scratch notes', body: '# Scratch notes\n' },
        effect: `Creates the Draft document "Scratch notes" in ${PROJECT}.`,
      }),
    ],
  };
  const documentCalls: string[] = [];
  const pages = new Map<string, string>();
  await installRoutes(page, [], [documentsReply]);
  const proposals = () => documentsReply.proposals!;
  const replace = (id: string, change: Record<string, unknown>) => {
    documentsReply.proposals = proposals().map(item => item['id'] === id ? { ...item, ...change } : item);
    return proposals().find(item => item['id'] === id)!;
  };
  // Registered after the generic mock, so these routes win. They follow ChatActionService:
  // a create runs on one click, Publish stores a proposal, Approve runs it.
  await page.route(/\/api\/runner\/task:[^/]+\/[^/]+\/orchestrator-chat\/(proposals\/[^/]+\/(approve|reject|undo)|actions)$/, async route => {
    const pathname = decodeURIComponent(new URL(route.request().url()).pathname);
    const now = new Date().toISOString();
    if (pathname.endsWith('/actions')) {
      const body = route.request().postDataJSON() as { kind: string; args: { document: string }; turnId: string };
      documentCalls.push(`publish-click:${body.args.document}`);
      const proposal = documentProposal('reply-documents-publish', {
        origin: 'person', kind: 'document.publish', args: body.args, turnId: body.turnId,
        effect: 'Publishes AS-W31 "Export retention options": moves it from Draft to documented, so it appears on the Documents list.',
      });
      documentsReply.proposals = [...proposals(), proposal];
      return json(route, { contextKey: CONTEXT_KEY, proposal });
    }
    const [, id, verb] = /proposals\/([^/]+)\/(approve|reject|undo)$/.exec(pathname)!;
    documentCalls.push(`${verb}:${id}`);
    const current = proposals().find(item => item['id'] === id)!;
    if (verb === 'undo') return json(route, { contextKey: CONTEXT_KEY, proposal: replace(id, { undoneAt: now }) });
    if (verb === 'reject') return json(route, { contextKey: CONTEXT_KEY, proposal: replace(id, { status: 'rejected' }) });
    if (current['kind'] === 'document.create') {
      const documentId = id === 'reply-documents-1' ? 'export-retention-options' : 'scratch-notes';
      pages.set(`${documentId}/index.md`, String((current['args'] as Record<string, unknown>)['body']));
      return json(route, { contextKey: CONTEXT_KEY, proposal: replace(id, {
        status: 'executed', finishedAt: now, resultId: documentId,
        resultKey: id === 'reply-documents-1' ? 'AS-W31' : 'AS-W32', resultPath: `docs/${documentId}/index.md`,
      }) });
    }
    return json(route, { contextKey: CONTEXT_KEY, proposal: replace(id, {
      status: 'executed', finishedAt: now, resultId: 'export-retention-options', resultKey: 'AS-W31',
    }) });
  });
  await page.route(/\/api\/projects\/[^/]+\/wiki\/files\/.+$/, async route => {
    const relPath = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^.*\/wiki\/files\//, '');
    const content = pages.get(relPath);
    return content === undefined ? route.fulfill({ status: 404, body: '{}' }) : json(route, { relPath, content });
  });

  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto(`/?job=${TASK_ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await expect(page.getByTestId('detail-panes')).toBeVisible({ timeout: 15_000 });
  await dismissDevErrorDialog(page);
  const sheet = page.getByTestId('orch-side-sheet');
  const click = (testId: string) => sheet.getByTestId(testId).click();

  // Create: one click, no approval block.
  const create = sheet.getByTestId('orch-chat-proposal-approve-reply-documents-1');
  await expect(create).toHaveText('Create draft');
  await expect(sheet.getByTestId('orch-chat-proposal-reply-documents-1').getByTestId('orch-chat-proposal-effect')).toHaveCount(0);
  await create.click();
  await click('orch-chat-proposal-approve-reply-documents-2');

  // Inline open: the Draft's page renders in the side sheet.
  const draft = sheet.getByTestId('orch-chat-document-draft-reply-documents-1');
  await expect(draft.getByTestId('orch-chat-document-draft-status-reply-documents-1')).toContainText('Draft');
  await expect(draft.getByTestId('orch-chat-document-draft-page').locator('table')).toContainText('30 days');
  await expect(sheet.getByTestId('orch-chat-document-draft-reply-documents-2')).toBeVisible();
  await setTheme(page, 'light');
  await captureWorkspace(page, testInfo, 'chat-document-draft-light');
  await setTheme(page, 'dark');
  await captureWorkspace(page, testInfo, 'chat-document-draft-dark');

  // Undo deletes the second Draft; its inline view goes away.
  await click('orch-chat-proposal-undo-reply-documents-2');
  await expect(sheet.getByTestId('orch-chat-proposal-reply-documents-2')).toContainText('Undone');
  await expect(sheet.getByTestId('orch-chat-document-draft-reply-documents-2')).toHaveCount(0);

  // Add to context makes the Draft an explicit chip.
  await click('orch-chat-document-context-reply-documents-1');
  await expect(sheet.getByTestId('orch-chat-document-context-reply-documents-1')).toHaveText('In context');

  // Publish asks first: the click stores a proposal, nothing is published before Approve.
  await click('orch-chat-document-publish-reply-documents-1');
  const publish = sheet.getByTestId('orch-chat-proposal-reply-documents-publish');
  await expect(publish).toContainText('Needs approval');
  await expect(publish.getByTestId('orch-chat-proposal-effect')).toContainText('appears on the Documents list');
  await expect(draft.getByTestId('orch-chat-document-draft-status-reply-documents-1')).toContainText('Publish needs approval');
  expect(documentCalls).toEqual([
    'approve:reply-documents-1', 'approve:reply-documents-2', 'undo:reply-documents-2', 'publish-click:export-retention-options',
  ]);
  await setTheme(page, 'light');
  await captureWorkspace(page, testInfo, 'chat-document-publish-approval-light');
  // A later answer proposes a move; the transcript read after the approval brings it in.
  documentsReply.proposals = [...proposals(), documentProposal('reply-documents-3', {
    kind: 'document.move', args: { document: 'AS-W31', to: 'archived' }, rationale: 'Superseded by the new policy.',
    effect: 'Moves AS-W31 "Export retention options" from documented to archived.',
  })];
  await click('orch-chat-proposal-approve-reply-documents-publish');
  await expect(draft.getByTestId('orch-chat-document-draft-status-reply-documents-1')).toContainText('Published');
  await expect(sheet.getByTestId('orch-chat-proposal-undo-reply-documents-1')).toHaveCount(0);
  await setTheme(page, 'dark');
  await captureWorkspace(page, testInfo, 'chat-document-published-dark');

  // Move: the approval block runs it only after Approve.
  const move = sheet.getByTestId('orch-chat-proposal-reply-documents-3');
  await expect(move).toContainText('Needs approval');
  await expect(move.getByTestId('orch-chat-proposal-effect')).toContainText('from documented to archived');
  expect(documentCalls.filter(call => call.endsWith('reply-documents-3'))).toEqual([]);
  await setTheme(page, 'light');
  await captureWorkspace(page, testInfo, 'chat-document-move-approval-light');
  await click('orch-chat-proposal-approve-reply-documents-3');
  await expect(move).toContainText('Done: AS-W31');
  expect(documentCalls.at(-1)).toBe('approve:reply-documents-3');

  // Open in tab opens the document's Studio tab.
  await click('orch-chat-document-open-reply-documents-1');
  await expect(page.getByTestId('workbench-viewer')).toBeVisible();
  await expect(page.getByTestId('orch-side-sheet')).toContainText('Questions automatically refer to Dossier AS-W31');
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
});

import type { Page, Route } from '@playwright/test';
import { cardTests } from '../../src/app/features/task-detail/components/card-tests/testing/card-tests-fixtures';

/** A fully mocked card for the Delivery tab (AGT-5864), opened through `#/tasks/<key>`. */
const WATCH_PATH = 'C:/fixtures/delivery-tab';
export const TASK_ID = 'agt-7010-delivery';
export const TASK_REF = 'AGT-7010';
const TASK_KEY = `${WATCH_PATH}::${TASK_ID}`;
const SHA = 'abcdef0123456789abcdef0123456789abcdef01';
const TITLE = 'Runner keeps the lease when a host restarts';
const FILES = ['backend/Features/Runner/RunLeaseService.cs', 'backend/Features/Runner/RunnerPlanes.cs'];
/** fixed-date: every time below is fixture data. */
const at = (time: string, day = 28) => `2026-12-${day}T${time}:00Z`;

export const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

export const resource = (name: string, data: unknown) => ({ id: TASK_ID, taskKey: TASK_KEY, projectId: 'fixture', attemptId: null,
  coreVersion: '3', resource: name, version: 'v1', computedAt: at('13:00'), state: 'ready', data, reason: null });

const deploy = (name: string, start: string, live: string, cards: number, check: string | null, seconds: number, extra = {}) => ({
  id: name, name, startedAt: start, liveSince: live, outcome: 'succeeded', cards, fullCheck: check, switchSeconds: seconds,
  containsCard: false, ...extra });

const deploys = [
  deploy('142', at('11:10'), at('11:34'), 9, 'green', 41),
  deploy('141', at('05:20'), at('05:41'), 14, 'green', 38),
  deploy('140', at('21:02', 27), at('21:30', 27), 6, 'red', 44),
  deploy('139', at('13:15', 27), at('13:40', 27), 11, null, 52),
  deploy('138', at('07:05', 27), at('07:29', 27), 4, 'green', 39),
];

const stop = (time: string, files: string[] | null, changedBy: string[] | null, moreCards = 0, day = 28) => ({
  at: at(time, day), deliverySha: SHA, developSha: SHA, files, changedBy, moreCards });

/** Two stops, then a repair card brings the delivery; no deploy has it yet. */
export function waitingDelivery() {
  return {
    document: false, integrationBranch: 'develop', deliveredAt: at('07:48'), integrationStatus: 'integrated',
    merge: { at: at('11:58'), sha: SHA, throughKey: 'AGT-7015' },
    fullCheck: { state: 'waiting', at: null },
    lanes: [
      { key: TASK_REF, title: TITLE, repair: false,
        attempts: [
          { number: 1, startedAt: at('16:20', 27), endedAt: at('17:35', 27), status: 'completed' },
          { number: 2, startedAt: at('06:55'), endedAt: at('07:48'), status: 'completed' }],
        reviews: [
          { number: 1, startedAt: at('17:40', 27), endedAt: at('18:02', 27), outcome: 'Concerns' },
          { number: 2, startedAt: at('07:52'), endedAt: at('08:20'), outcome: 'Pass' }],
        stops: [
          stop('18:10', [FILES[0]], ['AGT-6990'], 0, 27),
          stop('08:31', FILES, ['AGT-7002', 'AGT-6998', 'AGT-6991', 'AGT-6987', 'AGT-6985', 'AGT-6979'], 3)] },
      { key: 'AGT-7015', title: `Repair: ${TITLE}`, repair: true,
        attempts: [{ number: 1, startedAt: at('08:40'), endedAt: at('10:36'), status: 'completed' }],
        reviews: [{ number: 1, startedAt: at('10:41'), endedAt: at('11:22'), outcome: 'Pass' }], stops: [] },
    ],
    deploys: { live: false, liveId: null, next: { containsCard: true, waiting: 17 }, items: deploys },
  };
}

/** The same card after deploy 143 took it live. */
export function liveDelivery() {
  return { ...waitingDelivery(), fullCheck: { state: 'green', at: at('13:20') },
    deploys: { live: true, liveId: '143', next: null,
      items: [deploy('143', at('13:30'), at('13:52'), 17, 'green', 40, { containsCard: true }), ...deploys] } };
}

export function documentDelivery() {
  const delivery = waitingDelivery();
  return { ...delivery, document: true, fullCheck: null, deploys: null,
    merge: { at: at('08:31'), sha: SHA, throughKey: null }, lanes: [{ ...delivery.lanes[0], stops: [] }] };
}

/** `count` attempts with a review each and a stop after every third, one hour and a half apart. */
export function attemptsDelivery(count: number) {
  const time = (minutes: number) => new Date(Date.parse(at('06:00', 26)) + minutes * 60_000).toISOString();
  const rounds = Array.from({ length: count }, (_, index) => index);
  const end = count * 95;
  return { ...waitingDelivery(), deliveredAt: time(end - 40), merge: { at: time(end + 20), sha: SHA, throughKey: null },
    lanes: [{ key: TASK_REF, title: TITLE, repair: false,
      attempts: rounds.map(index => ({ number: index + 1, startedAt: time(index * 95), endedAt: time(index * 95 + 50), status: 'completed' })),
      reviews: rounds.map(index => ({ number: index + 1, startedAt: time(index * 95 + 54), endedAt: time(index * 95 + 78), outcome: 'Pass' })),
      stops: rounds.filter(index => index % 3 === 2).map(index => ({ ...stop('00:00', FILES, ['AGT-6990']), at: time(index * 95 + 84) })) }],
    deploys: { live: false, liveId: null, next: { containsCard: true, waiting: 17 }, items:
      [5, 4, 3, 2, 1].map(step => deploy(`${100 + step}`, time(end * step / 5 - 30), time(end * step / 5 - 10), 5, 'green', 40)) } };
}

function task(document: boolean) {
  const commit = { sha: SHA, shortSha: 'abcdef0', message: `feat(${TASK_REF}): keep the lease`, filesChanged: 2, files: FILES, at: at('07:48') };
  return { id: TASK_ID, taskKey: TASK_KEY, key: TASK_REF, displayKey: TASK_REF, title: TITLE, state: '5-human-review', kind: 'task',
    mode: document ? 'concept' : 'coding', agent: 'claude', cliType: 'claude', model: 'claude-opus-5-6', order: 1,
    createdAt: at('16:00', 27), lastActivity: at('12:00'), watchPath: WATCH_PATH, projectName: 'fixture',
    folderPath: `${WATCH_PATH}/${TASK_ID}`, sessionName: null, useOwnSession: null, lastUsage: null, execution: null,
    commit, commits: [commit], integration: { status: 'integrated', integrationBranch: 'develop', sha: SHA }, estimatedTokens: 0 };
}

/** The first read of a card page. `card` holds the fields that differ from the fixture. */
export function coreOf(info: ReturnType<typeof task>, card: Record<string, unknown> = {}) {
  return {
    state: 'ready', projectId: 'fixture', projectName: 'fixture', id: info.id, taskKey: info.taskKey, key: info.key, watchPath: WATCH_PATH,
    folderPath: info.folderPath, title: info.title, kind: 'task', taskType: 'feature', lane: info.state, archiveState: null,
    enteredLaneAt: at('08:20'), order: 1, mode: info.mode, released: false, pendingIntent: false, coreVersion: '3',
    pins: { model: info.model, modelExplicit: true, thinkingLevel: null, thinkingLevelExplicit: false, cliType: 'claude', contextMode: null,
      useOwnSession: null, allowWebAccess: false, noBranchExpected: false },
    actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
    blocking: { blockerType: null, blockerCondition: null, blockerStatus: null, blockerDescription: null, needsInput: null,
      dependencyBlocked: false, dependencyState: 'ready', dependencies: [] },
    runtime: { attemptId: null, runnerId: null, runnerName: null, hostname: null, executionStatus: null, location: 'none',
      heartbeatAt: null, leaseState: 'none', leaseId: null }, runtimeVersion: 'v1',
    statusSummary: { state: 'ready', text: 'Delivered.', originalBytes: 10, hash: 'status', cursor: null },
    ...card, state: 'ready', prompt: { state: 'ready', text: '# Fixture', originalBytes: 9, hash: 'prompt', cursor: null, continuationUrl: null },
    timeline: { state: 'ready', events: [], cursor: null, continuationUrl: null } };
}

/** @param card Fields of the card that differ from the fixture, such as a goal. */
export async function mockDeliveryTab(page: Page, delivery: { document: boolean }, card: Record<string, unknown> = {}) {
  const info = { ...task(delivery.document), ...card };
  const on = (pattern: string | RegExp, body: unknown, status = 200) => page.route(pattern, route => json(route, body, status));
  await on('**/api/**', []);
  await on('**/hubs/v1/studio/negotiate**', { connectionId: 'mock', connectionToken: 'mock', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }] });
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => { if (String(message).includes('"protocol"')) socket.send('{}\x1e'); });
  });
  await on('**/api/v1/studio/auth/status', { profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
  await on('**/api/v1/management/credential-inventory', { generatedAt: at('12:00'), items: [] });
  await on('**/api/environment**', { isDev: false, devTools: {} });
  await on('**/api/watch-paths**', [{ id: 'fixture', name: 'fixture', shortCode: 'AGT', path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]);
  await on(/\/api\/(?:v1\/)?workspaces(?:\?|$)/, [{ id: 'workspace', displayName: 'Workspace', sortOrder: 0, isDefault: true,
    color: null, createdAt: at('08:00', 1), projects: [{ sourceType: 'local-folder', id: 'fixture', displayName: 'fixture', shortCode: 'AGT',
      workspaceId: 'workspace', color: null, cliDefault: null, modelDefault: null, sortOrder: 0, storageLocation: WATCH_PATH,
      repositoryPath: WATCH_PATH, rootPath: WATCH_PATH, repositoryUrl: null, urls: [], archived: false, createdAt: at('08:00', 1) }] }]);
  await on('**/api/cli/usage**', { items: [] });
  await on('**/api/usage/cockpit**', {}, 503);
  await on('**/api/cli/quota**', { at: at('12:00'), snapshots: [] });
  await on('**/api/workspaces/*/quota/admission', { workspaceId: 'workspace', projects: [],
    workspace: { projectId: null, project: null, status: 'ok', message: null, overrideActive: false, codingAllowed: true, hostingAllowed: true, limited: false } });
  await on('**/api/projects/*/workbenches**', { items: [] });
  await on(/\/api\/projects\/[^/]+\/goals(\?|$)/, { projectName: 'fixture', folder: 'goals', count: 0, invalid: [], items: [] });
  await on(/\/api\/projects\/[^/]+\/milestones(\?|$)/, { error: 'offline' }, 503);
  await on('**/api/tasks/archive**', { items: [], total: 0, offset: 0, limit: 50 });
  await on(/\/api\/v1\/studio\/runner\/status(\?|$)/, { projects: {} });
  await on('**/api/tasks', [info]);
  await on('**/api/v1/studio/board**', { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
    codeNotComplete: [], autoReview: [], humanReview: [info], escalated: [], completed: [], archive: [] });
  const api = `**/api/tasks/${TASK_ID}`;
  await on(`${api}/tests**`, cardTests());
  await on(`${api}/runs**`, { runCount: 0, firstStartedAt: null, lastActivityAt: null, hasActiveRun: false, runs: [], promptEntries: [], refinements: [], runnerEvents: [] });
  await on(`${api}/session-events**`, { events: [], sessionChain: [] });
  await on(`${api}/plan**`, { hasPlan: false, source: null, snapshotCount: 0, activeItemId: null, items: [], unassignedSubActions: [] });
  await on(`${api}/pipeline**`, { pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
    execution: null, executions: [], config: {}, cost: null });
  await on(`${api}/provenance**`, { branch: 'task/AGT-7010', base: 'base0000', transitions: [], merge: null, landedState: 'merged-to-develop', commits: [],
    ladder: { branch: 'task/AGT-7010', branchTip: SHA, integrationBranch: 'develop', integrationHead: SHA, mergedToIntegration: true,
      releaseBranch: 'main', releaseHead: 'mainhead', releasedToRelease: false } });
  await on(new RegExp(`/api/tasks/${TASK_ID}/commits?(/(?:[0-9a-f]+/)?files)?(\\?|$)`), { commit: info.commit,
    files: FILES.map(path => ({ status: 'M', path, added: 12, removed: 3 })) });
  await page.route(new RegExp(`/api/tasks/${TASK_ID}/commits?/.*diff(\\?|$)`), route =>
    json(route, { diff: 'diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1 +1 @@\n-old\n+new\n' }));
  await on(new RegExp(`/api/tasks/(?:${TASK_REF}|${TASK_ID})/core(\\?|$)`), coreOf(info, card));
  await on(`${api}/details/documents**`, resource('documents', { name: 'status', markdown: 'Delivered.', summaryState: null }));
  await on(`${api}/details/usage**`, { error: 'offline' }, 503);
  await on(`${api}/details/review**`, resource('review', { reviewProjection: null, evidence: null }));
  await on(`${api}/details/git**`, resource('git', { mergeSignal: null, integration: info.integration, publishSignal: null,
    testEvidence: null, commit: info.commit, commits: info.commits, provenance: null }));
  await on(`${api}/details/overview**`, resource('overview', { decision: null, planningSpawn: null, conceptDossier: null,
    olderBriefDelivery: null, relatedWikiPages: [], creationSource: 'operator', completionClaim: null, parkedBlocker: null, needsInput: null,
    references: { dependsOn: [], relatedTo: [], blockedBy: [], supersedes: [] }, waitsOn: null, acceptanceAttemptGap: null }));
  await on(`${api}/details/delivery**`, resource('delivery', delivery));
  await on(new RegExp(`/api/tasks/(?:${TASK_REF}|${TASK_ID})(\\?|$)`), { info });
  return info;
}

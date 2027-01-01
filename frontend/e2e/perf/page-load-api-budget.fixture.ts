import type { Page } from '@playwright/test';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { fullMocks, mockApp, PROJECT } from '../helpers/project-hub-mocks';

/**
 * A Studio of the size measured for AGT-5641: a board of 1,000 cards, a long
 * Dossier catalogue, many projects and a large Git inventory. The four large
 * routes answer their query parameters like the server does; the server tests
 * `PageLoadReadsTests` hold that shape. `smallAnswers: false` ignores the
 * parameters, like a server from before them, so a spec can compare the page.
 */
export const CARDS = 1_000;
export const DOSSIERS = 230;
export const CARD = 'WEB-1';
export const DOSSIER_TITLE = 'Dossier 1 asks one question';

const STORAGE = '/srv/tasks/website';
const AT = '2026-11-24T09:00:00Z';
const text = (length: number) => 'The words of a card face. '.repeat(Math.ceil(length / 26)).slice(0, length);

const LANES = {
  ready: ['2-ready', 90], humanReview: ['5-human-review', 40], escalated: ['5a-escalated', 10], completed: ['6-completed', 860],
} as const;
type LaneName = keyof typeof LANES;
const EMPTY_LANES = { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
  codeNotComplete: [], autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [] };

function card(number: number, state: string) {
  const key = `WEB-${number}`;
  return {
    id: key, taskKey: `${STORAGE}::${key}`, key, displayKey: key, title: `Card ${number}`, state, order: number, agent: 'codex',
    createdAt: AT, watchPath: STORAGE, projectName: PROJECT, lastActivity: AT, enteredLaneAt: AT, kind: 'task', mode: 'coding',
    cliType: 'codex', model: null, shortVersion: 'The short version.', plainReason: 'It waits for a person.',
    execution: null, commit: null, commits: [], tags: [], folderPath: `${STORAGE}/${state}/${key}`, summary: text(2_600),
  };
}

let next = 1;
const BOARD = Object.fromEntries(Object.entries(LANES).map(([lane, [state, count]]) =>
  [lane, Array.from({ length: count }, () => card(next++, state))])) as Record<LaneName, ReturnType<typeof card>[]>;

/** `BoardCardSummary.Brief`: identity, lane and run facts, and the reason of a card that waits for a person. */
const BRIEF = ['id', 'taskKey', 'key', 'title', 'state', 'order', 'agent', 'createdAt', 'watchPath', 'projectName', 'lastActivity',
  'enteredLaneAt', 'kind', 'mode', 'execution'];
const BRIEF_DECISION = [...BRIEF, 'shortVersion', 'plainReason', 'model', 'cliType'];

function board(query: URLSearchParams) {
  if (query.get('full') === 'true') return { ...EMPTY_LANES, ...BOARD, gitStateAt: AT, stale: false };
  const brief = query.get('view') === 'brief';
  const lanes = Object.fromEntries(Object.entries(BOARD).map(([lane, cards]) => {
    const page = cards.slice(0, lane === 'completed' || cards.length > 100 ? 20 : 100);
    return [lane, brief ? page.map(item => Object.fromEntries(Object.entries(item)
      .filter(([name]) => (lane === 'humanReview' || lane === 'escalated' ? BRIEF_DECISION : BRIEF).includes(name)))) : page];
  }));
  const cut = Object.entries(BOARD).filter(([lane, cards]) => cards.length > (lanes[lane] as unknown[]).length);
  return {
    ...EMPTY_LANES, ...lanes, gitStateAt: AT, stale: false,
    laneTotals: { ...Object.fromEntries(Object.keys(EMPTY_LANES).map(lane => [lane, 0])),
      ...Object.fromEntries(Object.entries(BOARD).map(([lane, cards]) => [lane, cards.length])) },
    ...(brief ? {} : { laneReferences: Object.fromEntries(cut.map(([lane, cards]) =>
      [lane, cards.map(item => ({ projectName: PROJECT, key: item.key, enteredLaneAt: AT }))])) }),
  };
}

const WORKBENCHES = Array.from({ length: DOSSIERS }, (_, index) => ({
  id: `dossier-${index + 1}`, key: `WEB-W${index + 1}`, title: index === 0 ? DOSSIER_TITLE : `Dossier ${index + 1}`,
  status: index === 0 ? 'decision-pending' : index % 3 ? 'documented' : 'active',
  stateLabel: index === 0 ? 'Proposed' : index % 3 ? 'Current' : 'In delivery',
  column: index === 0 ? 'proposed' : index % 3 ? 'current' : 'in-delivery', phase: index === 0 ? 'decision-ready' : null,
  pattern: 'plan', valid: true, entryPath: `docs/dossier-${index + 1}/index.html`, updatedAtUtc: AT,
  openDecisionCount: index === 0 ? 1 : 0, error: null, sourceTaskKeys: [], summary: text(3_000),
}));
const LISTED = ['id', 'key', 'title', 'status', 'stateLabel', 'column', 'phase', 'pattern', 'valid', 'entryPath', 'updatedAtUtc', 'openDecisionCount'];

const dossiers = (query: URLSearchParams) => query.get('view') === 'index'
  ? { count: DOSSIERS, items: WORKBENCHES.map(item => ({ projectName: PROJECT,
    ...Object.fromEntries(Object.entries(item).filter(([name]) => LISTED.includes(name))) })) }
  : { projectName: null, count: DOSSIERS, currentCount: DOSSIERS, historyCount: 0,
    items: WORKBENCHES.map(workbench => ({ projectName: PROJECT, workbench })) };

const SETTINGS = Object.fromEntries([PROJECT, ...Array.from({ length: 39 }, (_, index) => `Project ${index + 1}`)].map(name => [name, {
  pickupMode: 'auto', executionLocation: 'local', integrationBranch: 'main', testingStrategy: 'balanced', localCodingAdmitted: true,
  repositoryVisibility: 'private', autoCommit: true, autoPushStrategy: 'never', maxParallelism: 2, laneSortStrategies: { '2-ready': 'manual' },
  pipelineSteps: {}, pipelineStepOrder: [], notes: text(16_000),
}]));

function settings(query: URLSearchParams) {
  const project = query.get('project');
  if (project) return { [project]: SETTINGS[project] };
  if (query.get('view') === 'board') return Object.fromEntries(Object.entries(SETTINGS)
    .map(([name, { pickupMode, laneSortStrategies }]) => [name, { pickupMode, laneSortStrategies }]));
  return SETTINGS;
}

const BRANCHES = Array.from({ length: 1_500 }, (_, index) => ({ name: `task/branch-${index + 1}`, upstream: null, kind: 'local', isCurrent: false,
  headSha: 'a'.repeat(40), ahead: 0, behind: 0, tasks: [], subject: text(1_500) }));
const inventory = (query: URLSearchParams) => query.get('view') === 'branches'
  ? { branches: BRANCHES.map(({ name, upstream }) => ({ name, upstream })) }
  : { projectName: PROJECT, repositoryPath: '/srv/repo/website', isRepo: true, currentBranch: 'main', worktrees: [], branches: BRANCHES,
    recentCommits: [], error: null, computedAt: AT, stale: false };

function core() {
  const info = BOARD.ready[0];
  return {
    state: 'ready', projectId: 'PROJ-WEB', projectName: PROJECT, id: info.id, taskKey: info.taskKey, key: info.key,
    watchPath: STORAGE, folderPath: info.folderPath, title: info.title, kind: 'task', taskType: 'feature', lane: info.state,
    archiveState: null, enteredLaneAt: AT, order: 1, mode: 'coding', released: false, pendingIntent: false, coreVersion: '1',
    pins: { model: null, modelExplicit: false, thinkingLevel: null, thinkingLevelExplicit: false, cliType: 'codex', contextMode: null,
      useOwnSession: null, allowWebAccess: false, noBranchExpected: false },
    actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
    blocking: { blockerType: null, blockerCondition: null, blockerStatus: null, blockerDescription: null, needsInput: null,
      dependencyBlocked: false, dependencyState: 'ready', dependencies: [] },
    runtime: { attemptId: null, runnerId: null, runnerName: null, hostname: null, executionStatus: null, location: 'none',
      heartbeatAt: null, leaseState: 'none', leaseId: null },
    runtimeVersion: 'v1', statusSummary: { state: 'missing', text: null, originalBytes: 0, hash: null, cursor: null },
    prompt: { state: 'ready', text: '# Card 1', originalBytes: 8, hash: 'prompt', cursor: null, continuationUrl: null },
    timeline: { state: 'ready', events: [], cursor: null, continuationUrl: null },
  };
}

export async function installLargeStudio(page: Page, smallAnswers = true): Promise<void> {
  await mockApp(page, fullMocks());
  const answer = (path: string, body: (query: URLSearchParams) => unknown) => page.route(url => url.pathname === path, route =>
    route.fulfill({ json: body(smallAnswers ? new URL(route.request().url()).searchParams : new URLSearchParams()) }));
  await answer('/api/v1/studio/board', board);
  await answer('/api/workbenches', dossiers);
  await answer('/api/projects/settings', settings);
  await answer('/api/git/inventory', inventory);
  await answer('/api/operator/attention', () => ({ items: [], count: 0 }));
  await answer('/api/operator/backups', () => ({ state: 'ok', stale: false, generatedAt: AT, warnings: [], backups: [], offHost: {} }));
  await answer('/api/v1/management/credential-inventory', () => ({ generatedAt: AT, items: [] }));
  await answer('/api/tasks/archive', () => ({ items: [], total: 0, offset: 0, limit: 50 }));
  await answer(`/api/tasks/${CARD}/core`, core);
  await answer('/api/operator/coding-capacity', () => ({ projects: [], subscriptions: [],
    fleet: { project: null, totalSlots: 0, usedSlots: 0, freeSlots: 0, ready: 0, claimableNow: 0, dependencyWidth: 0, cause: 'Fixture' } }));
  // These blocks show their own line without an answer; the shared fixture has no shape for them.
  await page.route(/\/api\/(projects\/[^/]+\/(quota-wait-policy|build-profile)|cli\/quota\/caps|workspaces\/.+\/quota)$/, route => route.fulfill({ status: 503, json: {} }));
  await answer(`/api/projects/${PROJECT}/snapshot`, () => ({ settings: SETTINGS[PROJECT] }));
  await answer(`/api/projects/${PROJECT}/execution`, () => ({ valid: true, issues: [], source: 'subject-commit' }));
  await answer('/api/operator/log', () => ({ entries: [], cursor: 0 }));
  await answer('/api/workspaces/ws/team-members', () => ({ teamMembers: [], modelCategories: [], instances: [] }));
  await answer('/api/workspaces/ws/team-members/budget', () => ({ poolTokens: 0, teamMembers: {}, instances: {} }));
  await answer(`/api/projects/${PROJECT}/milestones`, () => fixtureMilestoneList([]));
}

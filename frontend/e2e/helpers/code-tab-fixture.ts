import type { Page, Route } from '@playwright/test';
import type { CardStructureView } from '../../src/app/models/card-structure.model';
import { mockConnectedHub, stubMockedStudioSession } from './mocked-shell';

/** A mocked card with a change of many files, for the Code tab (AGT-5861). */
export const CODE_CARD = 'FIX-5861';
const ID = 'code-browser-card';
const PROJECT = 'Fixture Project';
const WATCH_PATH = '/tmp/fixture-project';
const HEAD_SHA = 'c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f6';
const BASE_SHA = '0a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d';
const MEASURED_SHA = '9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c';
const REPAIR_SHA = 'eeee4444aaaa5555bbbb6666cccc7777dddd8888';

interface FixtureFile {
  status: string; path: string; added: number; removed: number;
  oldPath?: string; binary?: boolean; truncated?: boolean;
}

export const BOARD_FILE = 'frontend/src/app/features/board/board-column.ts';
export const LARGE_FILE = 'backend/Features/Board/LaneCatalogue.cs';
export const TOO_LARGE_FILE = 'docs/reference/lane-export.json';

export const FILES: FixtureFile[] = [
  { status: 'M', path: BOARD_FILE, added: 9, removed: 4 },
  { status: 'M', path: 'frontend/src/app/features/board/board-column.html', added: 12, removed: 5 },
  { status: 'M', path: 'frontend/src/app/features/board/board-column.scss', added: 18, removed: 2 },
  { status: 'A', path: 'frontend/src/app/features/board/lane-limit/lane-limit.ts', added: 16, removed: 0 },
  { status: 'A', path: 'frontend/src/app/features/board/lane-limit/lane-limit.html', added: 14, removed: 0 },
  { status: 'A', path: 'frontend/src/app/features/board/lane-limit/lane-limit.spec.ts', added: 74, removed: 0 },
  { status: 'R', path: 'frontend/src/app/services/lane-order.service.ts', oldPath: 'frontend/src/app/features/board/lane-order.ts', added: 3, removed: 3 },
  { status: 'D', path: 'frontend/src/app/features/board/legacy-column.ts', added: 0, removed: 6 },
  { status: 'M', path: 'frontend/e2e/board/board-column.spec.ts', added: 31, removed: 6 },
  { status: 'M', path: 'backend/Features/Board/BoardEndpoints.cs', added: 22, removed: 7 },
  { status: 'M', path: LARGE_FILE, added: 2, removed: 1 },
  { status: 'M', path: 'backend/Features/Board/LaneLimits.cs', added: 41, removed: 0 },
  { status: 'M', path: 'backend.Tests/Board/BoardEndpointsTests.cs', added: 58, removed: 3 },
  { status: 'M', path: 'docs/guides/board.md', added: 11, removed: 2 },
  { status: 'A', path: 'docs/guides/board-column.png', added: 0, removed: 0, binary: true },
  { status: 'M', path: TOO_LARGE_FILE, added: 9200, removed: 4100, truncated: true },
  { status: 'M', path: 'package-lock.json', added: 240, removed: 96 },
];
// The first file to open is a changed source file, so the fixture's largest source change is the board column.
FILES[0] = { ...FILES[0], added: 64, removed: 12 };

export const COMMITS = [
  { sha: 'a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4', shortSha: 'a1b2c3d', subject: 'Show the lane limit on the board',
    at: '2026-12-28T02:12:00Z', files: 15, added: 9721, removed: 4231, kind: 'built' },
  { sha: 'b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5', shortSha: 'b2c3d4e', subject: 'Merge branch develop into the card',
    at: '2026-12-28T03:05:00Z', files: 212, added: 18240, removed: 7311, kind: 'joined' },
  { sha: HEAD_SHA, shortSha: HEAD_SHA.slice(0, 7), subject: 'Keep the limit when a lane is folded',
    at: '2026-12-28T04:33:00Z', files: 4, added: 86, removed: 20, kind: 'built' },
];

/** 400 lines of a component; the change touches the parts around line 24 and line 212. */
export const BOARD_LINES: string[] = Array.from({ length: 400 }, (_, index) => boardLine(index + 1));

function boardLine(number: number): string {
  const head: Record<number, string> = {
    1: "import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';",
    2: "import { LaneLimitComponent } from './lane-limit/lane-limit';",
    3: "import { LaneOrderService } from '../../services/lane-order.service';",
    5: '/** One lane of the board, with its cards and its limit. */',
    6: '@Component({',
    7: "  selector: 'app-board-column',",
    8: '  imports: [LaneLimitComponent],',
    9: '  changeDetection: ChangeDetectionStrategy.OnPush,',
    10: "  templateUrl: './board-column.html',",
    11: '})',
    12: 'export class BoardColumnComponent {',
    13: '  private readonly order = inject(LaneOrderService);',
    15: '  readonly lane = input.required<Lane>();',
    16: '  readonly cards = input.required<readonly Card[]>();',
    17: '  readonly folded = input(false);',
    19: '  /** Cards over the limit wait below the line, so the reader sees which ones are too many. */',
    20: '  readonly limit = computed(() => this.order.limitOf(this.lane()));',
    21: '  readonly within = computed(() => this.cards().slice(0, this.limit() ?? undefined));',
    22: '  readonly over = computed(() => this.limit() === null ? [] : this.cards().slice(this.limit()!));',
    23: "  readonly label = computed(() => `${this.cards().length} of ${this.limit() ?? 'any number of'} cards`);",
    25: '  cardsText(): string {',
    26: "    return this.folded() ? '' : this.label();",
    27: '  }',
    210: '  private stepUp(card: Card): void {',
    211: '    const index = this.within().indexOf(card);',
    212: '    if (index <= 0) return;',
    213: '    this.order.swap(this.lane(), index, index - 1);',
    214: '  }',
  };
  if (head[number] !== undefined) return head[number];
  if (number < 28) return '';
  const part = (number - 28) % 6;
  const name = `step${Math.floor((number - 28) / 6) + 1}`;
  return ['', `  /** Keeps the card in view while the lane moves. */`, `  ${name}(index: number): void {`,
    `    const next = Math.min(index + 1, this.cards().length - 1);`, `    this.order.focus(this.lane(), next);`, '  }'][part];
}

const line = (number: number): string => ` ${BOARD_LINES[number - 1]}`;
const BOARD_DIFF = [
  `diff --git a/${BOARD_FILE} b/${BOARD_FILE}`, `--- a/${BOARD_FILE}`, `+++ b/${BOARD_FILE}`,
  '@@ -13,8 +13,15 @@ export class BoardColumnComponent {',
  ...[13, 14, 15, 16, 17, 18].map(line),
  "-  readonly label = computed(() => `${this.cards().length} cards`);",
  ...[19, 20, 21, 22, 23].map(number => `+${BOARD_LINES[number - 1]}`),
  ...[24].map(line),
  ...[25, 26, 27].map(number => `+${BOARD_LINES[number - 1]}`),
  '@@ -203,5 +210,5 @@ private stepUp(card: Card): void {',
  ...[210, 211].map(line),
  '-    if (index === 0) return;',
  `+${BOARD_LINES[211]}`,
  ...[213, 214].map(line),
].join('\n') + '\n';

/** 5,000 lines of C#; a fifth of them wrap on a phone. */
const LARGE_LINES: string[] = Array.from({ length: 5000 }, (_, index) => index % 5 === 0
  ? `    /// <summary>Lane ${index + 1} keeps its own limit, so a full lane never blocks the lane beside it on the same board.</summary>`
  : `    public static readonly Lane Lane${index + 1} = new("lane-${index + 1}", order: ${index + 1}, limit: null);`);

function diffOf(file: FixtureFile): string {
  if (file.path === BOARD_FILE) return BOARD_DIFF;
  const head = `diff --git a/${file.oldPath ?? file.path} b/${file.path}\n`;
  if (file.binary) return `${head}new file mode 100644\nBinary files /dev/null and b/${file.path} differ\n`;
  if (file.status === 'A') return `${head}new file mode 100644\n--- /dev/null\n+++ b/${file.path}\n@@ -0,0 +1,${file.added} @@\n`
    + sample(file, file.added).map(text => `+${text}\n`).join('');
  if (file.status === 'D') return `${head}deleted file mode 100644\n--- a/${file.path}\n+++ /dev/null\n@@ -1,${file.removed} +0,0 @@\n`
    + sample(file, file.removed).map(text => `-${text}\n`).join('');
  if (file.path === LARGE_FILE) return `${head}@@ -2498,4 +2498,5 @@ public static class LaneCatalogue\n`
    + ` ${LARGE_LINES[2497]}\n-    // old lane\n+${LARGE_LINES[2498]}\n+${LARGE_LINES[2499]}\n ${LARGE_LINES[2500]}\n ${LARGE_LINES[2501]}\n`;
  return `${head}@@ -1,3 +1,4 @@\n ${sample(file, 3).join('\n ')}\n+${sample(file, 4)[3]}\n`
    + (file.truncated ? '\\ Agent Studio: patch truncated at the per-file limit\n' : '');
}

function sample(file: FixtureFile, count: number): string[] {
  if (file.path.endsWith('.md')) {
    return ['# The board', '', 'A lane shows **how many cards** it takes.', '', '- Fold a lane with its title.', '- A full lane keeps its cards.'].slice(0, count);
  }
  return Array.from({ length: count }, (_, index) => index ? `  readonly value${index} = ${index};` : `export class ${file.path.split('/').pop()!.replace(/\W/g, '')} {`);
}

function contentOf(path: string, files: FixtureFile[]): string {
  if (path === BOARD_FILE) return BOARD_LINES.join('\n') + '\n';
  if (path === LARGE_FILE) return LARGE_LINES.join('\n') + '\n';
  return sample(files.find(file => file.path === path)!, 12).join('\n') + '\n';
}

export interface CodeCardOptions {
  /** The card came to develop through a repair card. */
  repaired?: boolean;
  /** Called with the body of each chat message. */
  onChat?: (body: unknown) => void;
  /** Another change than FILES. */
  files?: FixtureFile[];
  /** What the Structure view reads (AGT-5862). */
  structure?: CardStructureView;
}

/** What `GET /api/tasks/{id}/tests` says for a change without tests. */
export function noTests(headSha: string): object {
  return { delivery: 'ready', headSha, files: [], rounds: [],
    totals: { newTests: 0, filesWithNewTests: 0, tests: 0, testFiles: 0, coveredLines: 0, lines: 0 },
    develop: { state: 'not-integrated', branch: 'develop', repairCard: null, tipSha: null, result: null, passed: null, failed: null,
      machine: null, durationSeconds: null, finishedAt: null, failedChecks: [] },
    coverage: { measured: false, commit: null, measuredAt: null, olderThanChange: false, files: [] } };
}

/** Answers every request of the shell and of the Code tab from the data above. */
export async function installCodeCard(page: Page, options: CodeCardOptions = {}): Promise<void> {
  const changed = options.files ?? FILES;
  const json = (route: Route, body: unknown, status = 200): Promise<void> =>
    route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: WATCH_PATH });
  await mockConnectedHub(page);

  const chain = COMMITS.map(({ sha, shortSha, subject, at, files }) => ({ sha, shortSha, message: subject, at, filesChanged: files, files: [] }));
  const card = {
    id: ID, key: CODE_CARD, taskKey: `${WATCH_PATH}::${ID}`, title: 'Show the limit of a lane on the board', state: '5-human-review',
    order: 1, agent: 'claude', cliType: 'claude', model: 'claude-opus-5-6', watchPath: WATCH_PATH, projectName: PROJECT,
    folderPath: `${WATCH_PATH}/5-human-review/${ID}`, commitCount: chain.length, ownerClientId: 'local-default',
  };
  const board = { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
    codeNotComplete: [], autoReview: [], humanReview: [card], escalated: [], review: [], completed: [], archive: [] };
  await page.route(/\/api\/(?:v1\/studio\/board|tasks\/grouped)/, route => json(route, board));
  await page.route('**/api/watch-paths**', route => json(route, [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route(/\/api\/git\/hygiene/, route => json(route, {}));
  await page.route('**/api/cli/usage**', route => json(route, { clis: [], at: '2026-12-28T00:00:00Z' }));
  await page.route('**/api/cli/quota**', route => json(route, { snapshots: [], at: '2026-12-28T00:00:00Z' }));
  await page.route('**/api/usage/cockpit**', route => json(route, {}, 503));
  await page.route(/\/api\/v1\/studio\/runner\/status/, route => json(route, { projects: {
    [PROJECT]: { projectName: PROJECT, mode: 'manual', activeJobId: null, activeExecution: null, queuedJobIds: [] } } }));

  const task = `/api/tasks/(?:${ID}|${CODE_CARD})`;
  const on = (tail: string, body: (url: URL) => unknown): Promise<void> =>
    page.route(new RegExp(`${task}/${tail}(\\?|$)`, 'i'), route => json(route, body(new URL(route.request().url()))));
  await on('runs', () => ({ runs: [] }));
  await on('session-events', () => ({ events: [], sessionChain: [] }));
  await on('claude-session', () => null);
  await on('code-review/list', () => ({ entries: [] }));
  await on('git/hygiene', () => ({ projectName: PROJECT, isRepo: true, isDirty: false, hasUpstream: true, ahead: 0, behind: 0, job: null, error: null }));
  await on('git/status', () => ({ isRepo: true, branch: 'develop', filesChanged: 0, totalAdded: 0, totalRemoved: 0, files: [], error: null }));
  await on('provenance', () => ({ branch: 'task/code', base: 'develop', transitions: [], merge: null, landedState: 'on-branch', commits: [],
    ladder: { branch: 'task/code', branchTip: HEAD_SHA, integrationBranch: 'develop', integrationHead: BASE_SHA, mergedToIntegration: false,
      releaseBranch: 'main', releaseHead: BASE_SHA, releasedToRelease: false } }));

  const sum = (key: 'added' | 'removed'): number => changed.reduce((total, file) => total + file[key], 0);
  const landed = options.repaired ? { sha: REPAIR_SHA, repairKey: 'FIX-5631', branch: 'develop' } : null;
  await on('commits/files', () => ({ files: changed, added: sum('added'), removed: sum('removed'), baseSha: BASE_SHA,
    headSha: landed?.sha ?? HEAD_SHA, landed }));
  await on('commits/diff', url => ({ diff: diffOf(changed.find(file => file.path === url.searchParams.get('path'))!), emptyReason: null }));
  // The tab row reads the tests of every card with commits.
  await on('tests', () => noTests(HEAD_SHA));
  if (options.structure) await on('code-structure', () => options.structure);
  const records = [...COMMITS].reverse().map(({ at, files, ...commit }) => ({ ...commit, authorDateUtc: at, filesChanged: files }));
  await on('commits', () => ({ commits: landed ? [{ sha: REPAIR_SHA, shortSha: REPAIR_SHA.slice(0, 7), subject: 'Integrate FIX-5631',
    authorDateUtc: '2026-12-28T06:10:00Z', filesChanged: changed.length, added: sum('added'), removed: sum('removed'), kind: 'repaired' }, ...records] : records }));
  await page.route(new RegExp(`${task}/commits/([0-9a-f]{40})/(files|diff|file)(\\?|$)`, 'i'), route => {
    const url = new URL(route.request().url());
    const [, sha, kind] = /commits\/([0-9a-f]{40})\/(\w+)/.exec(url.pathname)!;
    const path = url.searchParams.get('path') ?? '';
    if (kind === 'files') return json(route, { sha, files: changed.slice(0, 4) });
    if (kind === 'diff') return json(route, { diff: diffOf(changed.find(file => file.path === path)!), emptyReason: null });
    return path === TOO_LARGE_FILE ? json(route, { error: 'File content exceeds the history limit.' }, 413)
      : json(route, { sha, path, isBinary: false, content: contentOf(path, changed) });
  });

  // Nothing is measured for the new file, so its facts stay out.
  const measured = [BOARD_FILE, LARGE_FILE];
  await page.route(/\/code-quality\/files/, route => {
    const path = new URL(route.request().url()).searchParams.get('path') ?? '';
    const known = measured.includes(path);
    return json(route, { commit: MEASURED_SHA, total: known ? 1 : 0, page: 1, pageSize: 1,
      path: known ? [path] : [], changes: known ? [1] : [], usedByCount: known ? [7] : [] });
  });
  await page.route(/\/code-quality\/coverage/, route => json(route, { measured: true, measurementCommit: MEASURED_SHA, coverageCommit: MEASURED_SHA,
    summary: null, parts: [], files: measured.map(path => ({ path, counts: { lines: { covered: 147, total: 148 } } })) }));
  if (options.onChat) {
    await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, route => json(route, { project: PROJECT, turns: [] }));
    await page.route(/\/orchestrator-chat\/(?:recipient|follow-ups)/, route => json(route, { error: 'Not in this fixture.' }, 404));
    await page.route(/\/orchestrator-chat\/turns(?:\?.*)?$/, route => {
      if (route.request().method() !== 'POST') return route.fallback();
      options.onChat!(route.request().postDataJSON());
      return json(route, { turnId: 'turn-1' }, 202);
    });
  }

  const detail = { info: { ...card, sessionName: null, lastUsage: null, execution: null, commit: chain.at(-1), commits: chain },
    promptMarkdown: 'Show the limit of a lane.', statusMarkdown: 'The board shows the limit.', log: [], promptHistory: [], contextUsage: null,
    reviewEvidence: [], summaryState: { status: 'finished', startedAt: null, finishedAt: null, errorMessage: null } };
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/(?:${ID}|${CODE_CARD})(\\?|$)`, 'i'), route => json(route, detail));
  await page.route(new RegExp(`/api/(?:v1/)?tasks/(?:resolve|by-key)/`, 'i'), route => json(route, card));
  await on('core', () => ({
    state: 'ready', projectId: 'PROJ-001', projectName: PROJECT, id: ID, taskKey: card.taskKey, key: CODE_CARD, watchPath: WATCH_PATH,
    folderPath: card.folderPath, title: card.title, kind: 'task', taskType: 'feature', lane: '5-human-review', enteredLaneAt: '2026-12-28T04:40:00Z',
    order: 1, mode: 'coding', released: false, pendingIntent: false, coreVersion: '1', runtimeVersion: '1',
    pins: { model: card.model, modelExplicit: true, thinkingLevel: null, thinkingLevelExplicit: true, cliType: 'claude', contextMode: null,
      useOwnSession: null, allowWebAccess: false, noBranchExpected: false },
    actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
    blocking: { dependencyBlocked: false, dependencyState: 'ready', dependencies: [], dependsOn: [], blockedBy: [] },
    runtime: { location: 'none', leaseState: 'none', attemptId: null },
    statusSummary: { state: 'ready', text: detail.statusMarkdown, originalBytes: 26 }, prompt: { state: 'ready', text: detail.promptMarkdown, originalBytes: 25 },
    timeline: { state: 'ready', events: [], originalBytes: 0 },
  }));
  await on('details/(?:git|usage|review|history|documents|overview)', url => {
    const resource = url.pathname.split('/').pop()!;
    const name = url.searchParams.get('name') || 'prompt';
    const data: Record<string, unknown> = {
      git: { commit: chain.at(-1), commits: chain, mergeSignal: null, integration: null, publishSignal: null, testEvidence: null },
      usage: { tokenSummary: null, lastUsage: null, contextUsage: null }, review: { reviewProjection: null, evidence: [] },
      history: { promptHistory: [], titleHistory: [], log: [] }, documents: { name, markdown: detail.promptMarkdown, summaryState: null },
      overview: { decision: null, planningSpawn: null, conceptDossier: null, olderBriefDelivery: null, relatedWikiPages: [], creationSource: 'human',
        completionClaim: null, parkedBlocker: null, needsInput: null, waitsOn: null,
        references: { dependsOn: [], blockedBy: [], followUpOf: [], raisedFollowUps: [] } },
    };
    return { id: ID, taskKey: card.taskKey, projectId: 'PROJ-001', attemptId: null, coreVersion: '1', resource, version: '1',
      computedAt: '2026-12-28T04:40:00Z', state: 'ready', data: data[resource], reason: null };
  });
}

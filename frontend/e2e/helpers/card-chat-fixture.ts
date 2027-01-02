import type { Page, Route } from '@playwright/test';
import { deliveredCardTests } from '../../src/app/features/task-detail/components/card-tests/testing/card-tests-fixtures';
import type { CardTeamView } from '../../src/app/models/card-team.model';
import { waitingDelivery } from './delivery-tab-fixture';
import { stubMockedStudioSession } from './mocked-shell';
import { connections } from './related-tab-fixture';
import { installStreamedTurnBridge } from './streamed-chat-turns';

/**
 * AGT-5860: a card page with data on every tab, a team with every role the
 * card chat addresses, and a chat that stores what is sent. Everything is
 * mocked, so the specs and the pictures do not depend on a running model.
 */
const PROJECT = 'Fixture Project';
export const WATCH_PATH = '/tmp/fixture-project';
export const CARD = { id: 'card-chat-first', key: 'FIX-20' };
export const OTHER_CARD = { id: 'card-chat-second', key: 'FIX-21' };
export const COMMITS = ['1111111111111111111111111111111111111111', '2222222222222222222222222222222222222222'];
export const FILES = [
  'backend/Features/Team/TeamPresentation.cs',
  'backend/Features/Team/TeamRound.cs',
  'backend.Tests/TeamPresentationTests.cs',
];
export const PICTURE = { path: 'results/morning-round.png', caption: 'Morning round with own looks' };

const AT = '2026-12-20T09:00:00Z'; // fixed-date: card fixture
const DONE = '2026-12-20T09:42:00Z'; // fixed-date: card fixture

const TEAM = [
  member('riley', 'Riley', 'review-lead', 'Review'),
  member('casey', 'Casey', 'chief-of-staff', 'Chief of staff'),
  member('quinn', 'Quinn', 'quality-lead', 'Quality lead'),
  member('remy', 'Remy', 'release-manager', 'Release manager'),
  member('cora', 'Cora', 'cost-controller', 'Cost controller'),
];

function member(instanceId: string, name: string, roleId: string, role: string) {
  return { instanceId, handle: `@${instanceId}`, name, roleId, role };
}

export interface CardChatOptions {
  state?: string;
  running?: boolean;
  /** Members the recipient preview offers; the full team by default. */
  team?: typeof TEAM;
  /** What the team says about the card; nothing without it. */
  statements?: CardTeamView;
  /** Answer of the turns route for the next send, such as a refused focus. */
  refuse?: { status: number; code: string; error: string };
}

export interface CardChatCalls {
  sent: Record<string, unknown>[];
  /** Every start, stop or continue call of a card, with its body. */
  runs: { action: string; body: unknown }[];
}

const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

function commit(sha: string, files: string[], message: string) {
  return { sha, shortSha: sha.slice(0, 7), message, filesChanged: files.length, files, at: DONE };
}

function info(card: typeof CARD, options: CardChatOptions) {
  const commits = [commit(COMMITS[0], FILES, 'Show the team on the card'), commit(COMMITS[1], FILES.slice(0, 1), 'Keep own looks')];
  const state = options.state ?? '5-human-review';
  return {
    id: card.id, taskKey: `${WATCH_PATH}::${card.id}`, key: card.key, displayKey: card.key,
    title: card === CARD ? 'Show the team with its own looks' : 'Keep the morning round short',
    state, order: 1, agent: 'codex', cliType: 'codex', model: 'gpt-6.2-sol', createdAt: AT, lastActivity: DONE,
    watchPath: WATCH_PATH, projectName: PROJECT, folderPath: `${WATCH_PATH}/${state}/${card.id}`,
    sessionName: null, useOwnSession: null, lastUsage: null, ownerClientId: 'local-default', mode: 'coding',
    execution: options.running
      ? { jobId: card.id, jobKey: `${WATCH_PATH}::${card.id}`, processId: 1, startedAt: AT, status: 'running',
        exitCode: null, durationSeconds: null, model: 'gpt-6.2-sol' } : null,
    commit: commits[1], commits, commitCount: 2, transitiveWaiters: { count: 1, keys: [OTHER_CARD.key] },
    references: { dependsOn: [], blockedBy: [], followUpOf: [], raisedFollowUps: [] },
    tokenSummary: { calls: 9, inputTokens: 412000, outputTokens: 38000, cacheReadTokens: 2100000, cacheCreationTokens: 96000,
      totalTokens: 2646000, estimatedApiCostUsd: 6.42, allModelsPriced: true, lastModel: 'gpt-6.2-sol', lastUpdate: DONE, entries: [] },
    testEvidence: { runId: 'run-20', runCommit: COMMITS[1], runState: 'completed', runResult: 'passed', matchQuality: 'exact',
      direction: 'exact', distance: 0, diffContained: true, evidenceState: 'proven', awaitingEvidence: false,
      summary: '214 tests passed on the delivered commit.', sources: [], sourceCount: 1, sourceLabel: 'Gate log' },
    integration: null, mergeSignal: null, publishSignal: null, reviewProjection: null,
  };
}

const evidence = [{
  id: 'receipt-20', source: 'task-check', severity: 'info', title: 'Review round recorded',
  body: 'The own looks are shown for every member.', createdAt: DONE, runIndex: 2, artifacts: [], fileRefs: [],
  acknowledged: false, followupJobId: null,
}];

function usage(attempt: number, totalTokens: number, totalCostUsd: number) {
  const models = [{ model: 'gpt-6.2-sol', modelKnown: true, steps: 3, inputTokens: totalTokens - 52000, outputTokens: 12000,
    cacheReadTokens: 40000, cacheCreationTokens: 0, totalTokens, costUsd: totalCostUsd }];
  return { attempt, current: attempt === 2, startedAt: AT, completedAt: DONE, models, totalTokens, totalCostUsd,
    anyModelUnknown: false, tokenUsageAvailable: true };
}

/** What the Cost tab reads. The parts add up to the cost of the card. */
function cost(card: typeof CARD) {
  const record = (at: string, part: string, run: number | null, step: string | null, written: number, newInput: number, readAgain: number, costUsd: number) =>
    ({ at, part, run, step, model: 'GPT-6.2 Sol', written, newInput, readAgain, costUsd, containedInLater: false, containsEarlier: false });
  return {
    jobId: card.id, started: true, costUsd: 6.42, costComplete: true, subscription: true, costPer100LinesUsd: 3.06, changedLines: 210,
    parts: [{ part: 'build', costUsd: 4.3 }, { part: 'repairs', costUsd: 1.5 }, { part: 'reviews', costUsd: 0.62 }],
    records: [record('2026-12-20T09:18:00Z', 'build', 1, null, 24000, 280000, 1500000, 4.3), // fixed-date: card fixture
      record(DONE, 'repairs', 2, null, 9000, 90000, 480000, 1.5)],
    reviews: [record(DONE, 'reviews', null, 'aspect-code-quality', 5000, 42000, 120000, 0.62)],
    reviewsCostUsd: 0.62, comparedDays: 30,
    compared: [['card-9', 'FIX-9', 'Move the filter into the head', 9.8, 3.4], [card.id, card.key, 'Show the team with its own looks', 6.42, 3.06],
      ['card-12', 'FIX-12', 'Show dates on cards', 5.1, 1.9], ['card-15', 'FIX-15', 'Say why a run waits', 3.7, 4.2]]
      .map(([jobId, key, title, costUsd, costPer100LinesUsd]) => ({ jobId, key, title, costUsd, costPer100LinesUsd, thisCard: jobId === card.id })),
  };
}

function pipeline(id: string) {
  const steps = [['core-agent-run', 'Agent execution', 'core'], ['post-semantic-review', 'Review evidence', 'aspect']]
    .map(([step, label, kind]) => ({ id: step, label, displayName: label, kind, runMode: 'sequential', dependsOn: [], idempotent: false, stub: false }));
  const runs = [usage(1, 1804000, 4.3), usage(2, 842000, 2.12)];
  return {
    pipeline: { id: 'standard', displayName: 'Standard', version: 1, pre: [], core: [steps[0]], post: [steps[1]], allSteps: steps },
    execution: { pipelineId: 'standard', pipelineVersion: 1, jobId: id, startedAt: AT, completedAt: DONE, attempt: 2,
      steps: steps.map(step => ({ stepId: step.id, kind: step.kind, status: 'passed', startedAt: AT, completedAt: DONE, durationMs: 126000 })) },
    cost: { steps: [], totalInputTokens: 790000, totalOutputTokens: 12000, totalCacheReadTokens: 40000, totalCacheCreationTokens: 0,
      totalTokens: 842000, totalInputCostUsd: 1.98, totalOutputCostUsd: 0.12, totalCacheReadCostUsd: 0.02, totalCacheCreationCostUsd: 0,
      totalCostUsd: 2.12, anyModelUnknown: false },
    tokensByModel: { runs, totalByModel: [{ ...runs[0].models[0], steps: 6, totalTokens: 2646000, costUsd: 6.42 }],
      totalTokens: 2646000, totalCostUsd: 6.42, anyModelUnknown: false },
    config: {},
  };
}

const DIFF = [
  `diff --git a/${FILES[0]} b/${FILES[0]}`, `--- a/${FILES[0]}`, `+++ b/${FILES[0]}`, '@@ -36,7 +36,11 @@ public static class TeamPresentation',
  '     public static IReadOnlyList<TeamRow> Rows(Team team)', '     {', '-        return team.Members.Select(Row).ToArray();',
  '+        return team.Members', '+            .OrderBy(member => member.Order)', '+            .Select(member => Row(member, member.Look))',
  '+            .ToArray();', '     }', ' ', '     private static TeamRow Row(Member member, Look look)', '         => new(member.Name, look.Color, look.Picture);',
].join('\n');

function picture(label: string, tone: string): string {
  return `<svg xmlns="http://www.w3.org/2000/svg" width="640" height="400"><rect width="640" height="400" fill="${tone}"/>`
    + `<text x="40" y="210" font-family="sans-serif" font-size="34" fill="#1f2937">${label}</text></svg>`;
}

/** Mocks the Studio around two cards. Returns what the page sent. */
export async function installCardChat(page: Page, options: CardChatOptions = {}): Promise<CardChatCalls> {
  const calls: CardChatCalls = { sent: [], runs: [] };
  const cards = [CARD, OTHER_CARD].map(card => ({ card, info: info(card, options) }));
  const turns = new Map<string, Record<string, unknown>[]>();
  const grouped = { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    review: [], autoReview: [], humanReview: [] as unknown[], escalated: [], completed: [], archive: [] };
  (options.running ? grouped.progress as unknown[] : grouped.humanReview).push(...cards.map(entry => entry.info));
  const team = options.team ?? TEAM;

  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: WATCH_PATH });
  await page.route('**/api/**', async route => {
    const request = route.request();
    const url = new URL(request.url());
    const path = decodeURIComponent(url.pathname);

    const chat = /\/api\/runner\/(task:[^/]+\/[^/]+|project:[^/]+)\/orchestrator-chat(\/recipient)?$/.exec(path);
    if (chat?.[2]) {
      return json(route, { recipient: team[0] ?? null, reason: team.length ? 'multiple' : 'studio', candidates: team, unavailable: [] });
    }
    if (chat) {
      const stored = turns.get(chat[1]) ?? [];
      turns.set(chat[1], stored);
      if (request.method() === 'GET') {
        return json(route, { project: PROJECT, turns: stored, executionReadiness: { ready: true, code: 'ready', reason: null },
          executionContext: { executionKind: 'local', hostName: 'local', repoPath: WATCH_PATH, branch: 'develop', headSha: COMMITS[0], state: 'ready', capturedAt: AT } });
      }
      const body = request.postDataJSON() as Record<string, unknown>;
      calls.sent.push(body);
      if (options.refuse) return json(route, { code: options.refuse.code, error: options.refuse.error }, options.refuse.status);
      const to = team.find(entry => entry.instanceId === (body['recipient'] as { instanceId?: string } | undefined)?.instanceId);
      const at = new Date().toISOString();
      const reply = { id: `reply-${stored.length}`, ts: at, role: 'orchestrator', text: 'The answer names what the card shows here.',
        memberInstanceId: to?.instanceId, memberHandle: to?.handle, memberName: to?.name, memberRole: to?.role };
      stored.push({ id: `user-${stored.length}`, ts: at, role: 'user', text: String(body['text']) }, reply);
      return json(route, { project: PROJECT, reply });
    }
    if (/\/orchestrator-chat\/follow-ups$/.test(path)) return json(route, { items: [], runningTurnId: null });
    if (path === '/api/watch-paths') return json(route, [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]);
    if (path === '/api/v1/studio/board' || path === '/api/tasks/grouped') return json(route, grouped);
    if (path === '/api/v1/studio/runner/status') {
      return json(route, { projects: { [PROJECT]: { projectName: PROJECT, mode: 'manual', activeJobId: null, activeExecution: null, queuedJobIds: [] } } });
    }
    if (path === '/api/runner/global') return json(route, { mode: 'paused', activeProjects: [] });
    if (path === '/api/crash-recovery/pending') return json(route, { pending: [] });
    if (path === '/api/cli/quota') return json(route, { at: AT, snapshots: [], ttlSeconds: 600 });
    if (path === '/api/cli/usage') return json(route, { clis: [], at: AT });
    if (path === '/api/environment') return json(route, { isDev: false, devTools: {} });
    if (path === '/api/v1/studio/orchestrator/sessions') return json(route, { sessions: [] });
    if (path.startsWith('/api/v1/studio/orchestrator/context/')) {
      return json(route, { contextKey: path.split('/context/')[1], capturedAt: AT, digest: 'Card context', sources: [] });
    }
    if (path === '/api/tasks/reference-status') return json(route, { items: [] });
    if (/\/dossier-item-references$/.test(path)) return json(route, { prefixes: {}, dossiers: [] });
    if (/\/workbenches$/.test(path)) return json(route, { items: [] });
    if (/\/api\/cli\/[^/]+\/models$/.test(path)) return json(route, { models: [], source: 'card-chat-fixture' });
    if (path === '/api/fixture-picture') {
      return route.fulfill({ contentType: 'image/svg+xml', body: picture(url.searchParams.get('label') ?? '', '#dbe7f5') });
    }

    const costCard = /\/token-usage\/analysis\/cards\/([^/]+)\/cost$/.exec(path);
    if (costCard) return json(route, cost(costCard[1] === OTHER_CARD.id || costCard[1] === OTHER_CARD.key ? OTHER_CARD : CARD));
    if (/\/cycle-time\/tasks\//.test(path)) {
      return json(route, { project: PROJECT, capturedAt: DONE, task: null, taskKey: CARD.key, state: '5-human-review', phases: null });
    }

    // A link names the card by key, every later call by id.
    const named = /\/tasks\/([^/]+)(.*)$/.exec(path);
    const entry = cards.find(({ card }) => named?.[1] === card.id || named?.[1] === card.key);
    if (!named || !entry) return route.fallback();
    const rest = named[2];
    const prompt = '# Show the team\n\n## Acceptance criteria\n\n- [x] Every member shows its own look.\n- [ ] The morning round stays on one page.';
    const status = '# Status\n\n- Result: Success\n\n## Overview\n\n- Problem: The team looked the same everywhere.\n- Solution: Every member shows its own picture and colour.';
    if (/^\/(start|stop|continue)$/.test(rest) && request.method() === 'POST') {
      calls.runs.push({ action: rest.slice(1), body: request.postDataJSON() });
      return json(route, options.running ? { status: 'started' } : { status: 'queued', queued: { reason: 'project-busy', position: 1 } }, 202);
    }
    if (rest === '' && request.method() === 'GET') {
      return json(route, { info: entry.info, promptMarkdown: prompt, statusMarkdown: status, log: [], promptHistory: [], titleHistory: [],
        contextUsage: null, reviewEvidence: evidence, summaryState: null });
    }
    if (rest.startsWith('/details/')) {
      const resource = rest.slice('/details/'.length);
      const name = url.searchParams.get('name') ?? 'prompt';
      const data: Record<string, unknown> = {
        git: { commit: entry.info.commit, commits: entry.info.commits, mergeSignal: null, integration: null, publishSignal: null, testEvidence: entry.info.testEvidence },
        usage: { tokenSummary: entry.info.tokenSummary, lastUsage: null, contextUsage: null },
        review: { reviewProjection: null, evidence }, history: { promptHistory: [], titleHistory: [], log: [] },
        documents: { name, markdown: name === 'prompt' ? prompt : status, summaryState: null },
        overview: { decision: null, planningSpawn: null, conceptDossier: null, olderBriefDelivery: null, relatedWikiPages: [], creationSource: 'human',
          completionClaim: null, parkedBlocker: null, needsInput: null, references: entry.info.references, waitsOn: null },
        connections: connections(), delivery: waitingDelivery(), skills: { receipts: [] },
      };
      return json(route, { id: entry.card.id, taskKey: entry.info.taskKey, projectId: PROJECT, attemptId: null, coreVersion: '1', resource,
        version: '1', computedAt: DONE, state: 'ready', data: data[resource] ?? null, reason: null });
    }
    if (rest === '/core') return json(route, { error: 'Not in this fixture.' }, 404);
    if (rest === '/team' && options.statements) return json(route, options.statements);
    if (rest === '/tests') return json(route, deliveredCardTests());
    if (rest === '/short-brief') return json(route, { brief: null, changed: false, waiting: false, canRequest: false, gaveUp: false });
    if (rest === '/pipeline') return json(route, pipeline(entry.card.id));
    if (rest === '/plan') return json(route, { hasPlan: false, source: null, snapshotCount: 0, activeItemId: null, softEstimateMedian: null, items: [], unassignedSubActions: [] });
    if (rest === '/agent-work-summary') return json(route, { calls: 0, toolCalls: 0, toolCounts: [], recovered: false });
    if (rest === '/runs') return json(route, { runs: [] });
    if (rest === '/session-events') return json(route, { events: [], sessionChain: [] });
    if (rest === '/claude-session') return json(route, null);
    if (rest === '/git/hygiene') return json(route, { projectName: PROJECT, isRepo: true, isDirty: false, hasUpstream: true, ahead: 0, behind: 0, job: null, error: null });
    if (rest === '/git/status') return json(route, { isRepo: true, branch: 'main', filesChanged: 0, totalAdded: 0, totalRemoved: 0, files: [], error: null });
    if (rest === '/provenance') {
      return json(route, { branch: `task/${entry.card.id}`, base: 'develop', transitions: [], merge: null, landedState: 'branch-only', commits: [],
        ladder: { branch: `task/${entry.card.id}`, branchTip: COMMITS[1], integrationBranch: 'develop', integrationHead: COMMITS[0],
          mergedToIntegration: false, releaseBranch: 'main', releaseHead: COMMITS[0], releasedToRelease: false } });
    }
    if (rest === '/code-review/list') return json(route, { entries: [] });
    if (/^\/commits?(\/[0-9a-f]+)?\/diff$/.test(rest)) return json(route, { diff: DIFF });
    if (/^\/commits(\/[0-9a-f]+)?\/files$/.test(rest)) {
      const changed = rest.includes(COMMITS[1]) ? FILES.slice(0, 1) : FILES;
      return json(route, { sha: COMMITS[1], files: changed.map((file, index) => ({ status: 'M', path: file, added: 12 - index * 3, removed: 2 })) });
    }
    if (rest === '/commit') return json(route, { commit: entry.info.commit, files: [{ status: 'M', path: FILES[0], added: 4, removed: 1 }] });
    if (rest === '/screenshots') {
      const shots = [PICTURE, { path: 'results/team-page.png', caption: 'Team page' }];
      return json(route, { jobId: entry.card.id, screenshots: shots.map(shot => ({
        jobId: entry.card.id, jobTitle: entry.info.title, projectName: PROJECT, watchPath: WATCH_PATH, fileName: shot.path.split('/')[1],
        relativePath: shot.path, url: `/api/fixture-picture?label=${encodeURIComponent(shot.caption)}`, caption: shot.caption, width: 640, height: 400,
        status: 'passed', source: 'mocked', capturedAt: DONE, modifiedAt: DONE })) });
    }
    if (rest === '/picture-pairs') return json(route, { pairs: [] });
    return route.fallback();
  });
  await installStreamedTurnBridge(page);
  return calls;
}

import type { Page } from '@playwright/test';

/**
 * A card with three attempts over four days for the Activity and Cost tabs
 * (AGT-5866). Every route is answered here, so the specs need no backend data.
 * Run 2 continues the conversation of run 1, run 3 starts a new one.
 */
const PROJECT = 'fixture';
const WATCH_PATH = 'C:/fixtures/card-activity';
const JOB_ID = 'card-activity-fixture';
export const CARD_KEY = 'FIX-100';
const FIXTURE_NOW = '2026-12-28T12:00:00Z';

export type CardHistory = 'finished' | 'running' | 'not-started' | 'no-usage' | 'in-review';

interface TimelineRow {
  ts: string;
  kind: string;
  actor: string;
  summary: string;
  runId?: string;
  details?: Record<string, string>;
}

const at = (day: number, time: string) => `2026-12-${day}T${time}:00Z`;

const lane = (ts: string, from: string, to: string, actor = 'system'): TimelineRow => ({
  ts, kind: 'lane_changed', actor, summary: `${from} to ${to}`, details: { from, to },
});
const step = (ts: string, name: string, status = 'passed', findings?: string): TimelineRow => ({
  ts, kind: 'post_step_finished', actor: 'system', summary: `${name} ${status}`,
  details: { stepId: name.toLowerCase().replaceAll(' ', '-'), status, durationMs: '240000', ...(findings ? { findings } : {}) },
});
const run = (start: string, end: string, id: string, status: string, seconds: number): TimelineRow[] => [
  { ts: start, kind: 'runner_slot_admission', actor: 'system', summary: 'Admitted to slot 1/4', details: { slot: '1', maxParallelism: '4' } },
  { ts: start, kind: 'agent_run_started', actor: 'agent', summary: 'Claude run started', runId: id },
  { ts: start, kind: 'execution_context', actor: 'system', summary: 'Context captured', runId: id, details: { cli: 'claude', model: 'claude-opus-5' } },
  { ts: end, kind: 'agent_run_finished', actor: 'agent', summary: `Claude run ${status} after ${seconds} s`, runId: id,
    details: { cli: 'claude', status, durationSeconds: String(seconds) } },
];

const TIMELINE: TimelineRow[] = [
  { ts: at(25, '08:00'), kind: 'prompt_created', actor: 'human:owner@example.com', summary: 'Prompt created', details: { targetState: '2-ready' } },
  { ts: at(25, '08:02'), kind: 'brief_check_passed', actor: 'system', summary: 'The brief names a goal and its acceptance.', details: { model: 'claude-haiku-5-5', durationMs: '9000' } },
  lane(at(25, '09:30'), '2-ready', '3-progress'),
  ...run(at(25, '09:30'), at(25, '11:10'), 'run_1', 'completed', 6000),
  lane(at(25, '11:10'), '3-progress', '4-auto-review'),
  step(at(25, '11:20'), 'Build and tests'),
  step(at(25, '11:34'), 'Code quality', 'failed', 'The bar chart has no text for a screen reader.'),
  { ts: at(25, '11:35'), kind: 'quality_loop_reopened', actor: 'quality-loop', summary: 'Re-opened: the bar chart has no text for a screen reader.',
    details: { gap: 'The bar chart has no text for a screen reader. Add a label to each bar that says the same as the picture.', attempt: '1', maxAttempts: '3' } },
  lane(at(25, '11:35'), '4-auto-review', '2-ready'),
  lane(at(26, '07:05'), '2-ready', '3-progress'),
  ...run(at(26, '07:05'), at(26, '07:55'), 'run_2', 'failed', 3000),
  { ts: at(26, '07:56'), kind: 'orchestrator_escalated', actor: 'orchestrator', summary: 'Escalated to human after the host lost its connection.', details: { reason: 'The host lost its connection during the run.' } },
  lane(at(26, '07:56'), '3-progress', '5e-escalated'),
  lane(at(26, '12:20'), '5e-escalated', '2-ready', 'human:owner@example.com'),
  { ts: at(26, '12:20'), kind: 'operator_requeued', actor: 'human:owner@example.com', summary: 'Operator requeued the card', details: { reason: 'The host is back.' } },
  lane(at(26, '13:00'), '2-ready', '3-progress'),
  ...run(at(26, '13:00'), at(26, '14:45'), 'run_3', 'completed', 6300),
  lane(at(26, '14:45'), '3-progress', '4-auto-review'),
  step(at(26, '14:58'), 'Build and tests'),
  step(at(26, '15:10'), 'Code quality'),
  step(at(26, '15:22'), 'Interface review'),
  { ts: at(26, '15:25'), kind: 'orchestrator_verdict_accepted', actor: 'orchestrator', summary: 'Verdict accepted: every review passed.' },
  lane(at(26, '15:25'), '4-auto-review', '5-human-review'),
  { ts: at(28, '08:40'), kind: 'human_review_decided', actor: 'human:member@example.com', summary: 'Human review accepted', details: { decision: 'accept' } },
  lane(at(28, '08:40'), '5-human-review', '6-completed', 'human:member@example.com'),
  { ts: at(28, '08:52'), kind: 'merged_in', actor: 'system', summary: 'Merged into main as 4f2c19ab.', details: { sha: '4f2c19ab' } },
];

const runRecord = (index: number, startedAt: string, endedAt: string | null, status: string, seconds: number | null, lines: [number, number | null]) => ({
  index, intent: index === 1 ? 'start' : 'continue', startedAt, endedAt, status, result: status === 'completed' ? 'done' : status,
  cli: 'claude', model: 'claude-opus-5', exitCode: status === 'failed' ? 1 : 0, durationSeconds: seconds,
  executionLocation: { state: 'finished', executionKind: 'remote', hostDisplayName: 'build-host-1' },
  inputSessionId: index === 2 ? 's-1' : null, capturedSessionId: index === 3 ? 's-2' : 's-1', resumed: index === 2,
  reason: status === 'failed' ? 'The host lost its connection during the run.' : null,
  userFollowup: null, lineStart: lines[0], lineEnd: lines[1], headShaBefore: null, headShaAfter: null, contextRef: null,
});

const RUNS = [
  runRecord(1, at(25, '09:30'), at(25, '11:10'), 'completed', 6000, [1, 2]),
  runRecord(2, at(26, '07:05'), at(26, '07:55'), 'failed', 3000, [3, 4]),
  runRecord(3, at(26, '13:00'), at(26, '14:45'), 'completed', 6300, [5, 6]),
];
const LIVE_RUN = runRecord(4, at(28, '11:20'), null, 'running', null, [7, null]);

const OUTPUT = [1, 2, 3, 4].flatMap(index => [
  { timestamp: at(25, '09:30'), stream: 'stdout', text: `Attempt ${index}: reading the brief` },
  { timestamp: at(25, '09:31'), stream: 'stdout', text: `Attempt ${index}: last line of the log` },
]);

const span = (phase: string, from: string, to: string) => ({ phase, from, to });
const SPANS = [
  span('waiting', at(25, '08:00'), at(25, '09:30')), span('building', at(25, '09:30'), at(25, '11:10')),
  span('review', at(25, '11:10'), at(25, '11:35')), span('waiting', at(25, '11:35'), at(26, '07:05')),
  span('building', at(26, '07:05'), at(26, '07:55')), span('waiting', at(26, '07:55'), at(26, '07:56')),
  span('waits-for-you', at(26, '07:56'), at(26, '12:20')), span('waiting', at(26, '12:20'), at(26, '13:00')),
  span('building', at(26, '13:00'), at(26, '14:45')), span('review', at(26, '14:45'), at(26, '15:25')),
  span('waits-for-you', at(26, '15:25'), at(28, '08:40')),
];
const LIVE_SPANS = [...SPANS, span('waiting', at(28, '08:40'), at(28, '11:20')), span('building', at(28, '11:20'), FIXTURE_NOW)];

function phases(spans: typeof SPANS, open: boolean) {
  const seconds = (items: typeof SPANS) => items.reduce((sum, item) => sum + (Date.parse(item.to) - Date.parse(item.from)) / 1000, 0);
  return {
    from: spans[0].from, to: spans.at(-1)!.to, open, seconds: seconds(spans), spans,
    totals: ['building', 'review', 'waiting', 'waits-for-you'].map(phase => ({ phase, seconds: seconds(spans.filter(item => item.phase === phase)) })),
  };
}

const record = (time: string, part: string, run: number | null, step: string | null, model: string, counts: [number, number, number], costUsd: number,
  flags: { containedInLater?: boolean; containsEarlier?: boolean } = {}) => ({
  at: time, part, run, step, model, written: counts[0], newInput: counts[1], readAgain: counts[2], costUsd,
  containedInLater: flags.containedInLater ?? false, containsEarlier: flags.containsEarlier ?? false,
});

const COST = {
  jobId: JOB_ID, started: true, costUsd: 11.55, costComplete: true, subscription: true, costPer100LinesUsd: 2.75, changedLines: 420,
  parts: [{ part: 'build', costUsd: 10 }, { part: 'repairs', costUsd: 0.8 }, { part: 'reviews', costUsd: 0.75 }],
  records: [
    record(at(25, '11:10'), 'build', 1, null, 'Opus 5', [200_000, 600_000, 4_000_000], 10, { containedInLater: true }),
    record(at(26, '07:55'), 'repairs', 2, null, 'Opus 5', [210_000, 630_000, 4_200_000], 10.5, { containsEarlier: true }),
    record(at(26, '14:45'), 'repairs', 3, null, 'Opus 5', [8_000, 10_000, 100_000], 0.3),
  ],
  reviews: [
    record(at(25, '11:34'), 'reviews', null, 'aspect-code-quality', 'Sonnet 5', [9_000, 60_000, 50_000], 0.33),
    record(at(26, '15:10'), 'reviews', null, 'aspect-code-quality', 'Sonnet 5', [6_000, 50_000, 40_000], 0.25),
    record(at(26, '15:22'), 'reviews', null, 'aspect-ui-design', 'Sonnet 5', [5_000, 30_000, 10_000], 0.17),
  ],
  reviewsCostUsd: 0.75,
  compared: [
    ['job-90', 'FIX-90', 'Move the filter into the head', 14.2, 3.1], ['job-87', 'FIX-87', 'Show dates on cards', 12.9, 1.9],
    [JOB_ID, CARD_KEY, 'Show where the time of a card went', 11.55, 2.75], ['job-95', 'FIX-95', 'Keep the chosen column', 11.1, null],
    ['job-82', 'FIX-82', 'Read one report at a time', 9.4, 2.2], ['job-79', 'FIX-79', 'Say why a run waits', 8.8, 4.4],
  ].map(([jobId, key, title, costUsd, costPer100LinesUsd]) => ({ jobId, key, title, costUsd, costPer100LinesUsd, thisCard: jobId === JOB_ID })),
  comparedDays: 30,
};

/** The per-run usage the pipeline read answers with; its records are not reduced. */
const USAGE_BY_RUN = (() => {
  const runs = COST.records.map((item, index) => ({
    attempt: index + 1, current: index === 2, startedAt: RUNS[index].startedAt, completedAt: item.at,
    models: [{ model: 'claude-opus-5', modelKnown: true, thinkingLevel: 'high', steps: 1, inputTokens: item.newInput, outputTokens: item.written,
      cacheReadTokens: item.readAgain, cacheCreationTokens: 0, totalTokens: item.newInput + item.written + item.readAgain, costUsd: item.costUsd }],
    totalTokens: item.newInput + item.written + item.readAgain, totalCostUsd: item.costUsd, anyModelUnknown: false, tokenUsageAvailable: true,
  }));
  const sum = (value: (item: (typeof runs)[number]) => number) => runs.reduce((total, item) => total + value(item), 0);
  return { runs, totalTokens: sum(item => item.totalTokens), totalCostUsd: sum(item => item.totalCostUsd), anyModelUnknown: false,
    totalByModel: [{ ...runs[0].models[0], steps: runs.length, inputTokens: sum(item => item.models[0].inputTokens), outputTokens: sum(item => item.models[0].outputTokens),
      cacheReadTokens: sum(item => item.models[0].cacheReadTokens), totalTokens: sum(item => item.totalTokens), costUsd: sum(item => item.totalCostUsd) }] };
})();

const EMPTY_COST = { ...COST, costUsd: 0, costPer100LinesUsd: null, changedLines: null, subscription: false, parts: [], records: [], reviews: [], reviewsCostUsd: 0, compared: [] };

function costFor(history: CardHistory) {
  if (history === 'not-started') return { ...EMPTY_COST, started: false };
  return history === 'no-usage' ? EMPTY_COST : COST;
}

function detail(history: CardHistory) {
  const state = { finished: '6-completed', running: '3-progress', 'not-started': '0-backlog', 'no-usage': '5-human-review', 'in-review': '5-human-review' }[history];
  return {
    info: {
      id: JOB_ID, key: CARD_KEY, taskKey: `${WATCH_PATH}::${JOB_ID}`, title: 'Show where the time of a card went', state,
      agent: 'claude', cliType: 'claude', model: 'claude-opus-5', thinkingLevel: 'high', watchPath: WATCH_PATH, projectName: PROJECT,
      folderPath: `${WATCH_PATH}/${state}/${JOB_ID}`, sessionName: null, lastUsage: null,
      execution: history === 'running' ? { status: 'running', startedAt: LIVE_RUN.startedAt, completedAt: null, durationSeconds: null, model: 'claude-opus-5' } : null, order: 1, commit: null, commits: [],
      createdAt: at(25, '08:00'), lastActivity: at(28, '08:52'), ownerClientId: 'local-default',
    },
    promptMarkdown: 'Show where the time of a card went.', statusMarkdown: '', log: [], promptHistory: [], contextUsage: null, reviewEvidence: [],
    summaryState: { status: 'none', startedAt: null, finishedAt: null, errorMessage: null },
  };
}

export async function installCard(page: Page, history: CardHistory = 'finished', theme: 'light' | 'dark' = 'light'): Promise<void> {
  await page.clock.setFixedTime(new Date(FIXTURE_NOW));
  await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
  const answer = (url: string | RegExp, body: unknown, status = 200) => page.route(url, route =>
    route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) }).catch(() => undefined));
  const started = history !== 'not-started';
  const runs = started ? history === 'running' ? [...RUNS, LIVE_RUN] : RUNS : [];
  const task = `/api/tasks/${JOB_ID}`;
  const card = detail(history);

  await answer('**/api/**', []);
  await answer('**/api/v1/studio/auth/status', { profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
  await answer('**/api/v1/studio/board**', {
    preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], autoReview: [], humanReview: [], completed: [], archive: [],
  });
  await answer('**/api/tasks/archive**', { items: [], jobs: [], total: 0 });
  await answer('**/api/watch-paths**', [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]);
  await answer(/\/api\/git\/hygiene(\?|$)/, {});
  await answer('**/api/environment**', { isDev: false, devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false } });
  await answer('**/api/cli/usage**', { items: [] });
  await answer('**/api/cli/quota**', { at: FIXTURE_NOW, snapshots: [] });
  await answer(/\/api\/v1\/studio\/runner\/status(\?|$)/, { projects: { [PROJECT]: {
    projectName: PROJECT, mode: 'manual', activeJobId: history === 'running' ? JOB_ID : null, activeExecution: null, queuedJobIds: [],
  } } });
  await answer(new RegExp(`${task}/output(\\?|$)`), started ? OUTPUT.slice(0, runs.length * 2) : []);
  await answer(new RegExp(`${task}/timeline(\\?|$)`), started ? TIMELINE : TIMELINE.slice(0, 1));
  await answer(new RegExp(`${task}/pipeline(\\?|$)`), { pipeline: { id: 'standard-task-pipeline', displayName: 'Standard', version: 1, pre: [], core: [], post: [], allSteps: [] }, execution: null, tokensByModel: started && history !== 'no-usage' ? USAGE_BY_RUN : null });
  await answer(new RegExp(`${task}/runs(\\?|$)`), {
    runCount: runs.length, firstStartedAt: runs[0]?.startedAt ?? null, lastActivityAt: null, hasActiveRun: history === 'running', runs,
  });
  await answer(new RegExp(`${task}/session-events(\\?|$)`), { events: [], sessionChain: [] });
  await answer(new RegExp(`${task}/claude-session(\\?|$)`), null);
  await answer(new RegExp(`${task}/git/status(\\?|$)`), { isRepo: true, branch: 'main', filesChanged: 0, totalAdded: 0, totalRemoved: 0, files: [], error: null });
  await answer(new RegExp(`/api/v1/projects/[^/]+/tasks/(?:${JOB_ID}|${CARD_KEY})(\\?|$)`), card);
  // A saved model stays, as the page reads the card again after the write.
  await page.route(new RegExp(`${task}/model(\\?|$)`), route => {
    card.info.model = (route.request().postDataJSON() as { model: string }).model;
    return route.fulfill({ contentType: 'application/json', body: '{}' });
  });
  await answer(/\/cycle-time\/tasks\//, {
    project: PROJECT, capturedAt: FIXTURE_NOW, task: null, taskKey: CARD_KEY, state: detail(history).info.state,
    phases: !started ? null : history === 'running' ? phases(LIVE_SPANS, true) : phases(SPANS, false),
  });
  await answer(/\/token-usage\/analysis\/cards\/[^/]+\/cost/, costFor(history));
}

export async function openCard(page: Page, pane: 'activity' | 'cost'): Promise<void> {
  await page.goto(`/?job=${encodeURIComponent(JOB_ID)}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  const tab = page.getByTestId(`task-pane-tab-${pane}`);
  await tab.click();
  await page.waitForLoadState('networkidle').catch(() => undefined);
}

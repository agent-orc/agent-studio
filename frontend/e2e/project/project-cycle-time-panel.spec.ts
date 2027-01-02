import { expect, test, type Page, type Route } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { setSettledTheme, setTheme, setThemeThroughControl } from '../helpers/theme';
import { runTimeCardsFixture, runTimeDocsOnlyFixture, runTimeFixture } from '../../src/app/features/project-cycle-time/components/cycle-time-run-time/run-time-fixtures';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { integrationLaneFixture } from '../../src/app/features/project-cycle-time/components/integration-lane/integration-lane-fixtures';

/**
 * Project Deck "Cycle Time" rail. Fully mocked (only the frontend is needed):
 * the cycle-time endpoint answers with a deterministic payload, so the spec
 * proves the calm surface, the window selector round trip, the highlighted
 * gate and integration rows, the composition bar in lane order, sorting in
 * the drill-down, and both themes. Screenshots are labelled `--mocked`.
 */

const PROJECT_ID = 'PROJ-910';
const PROJECT_NAME = 'Cycle Demo';
const RESULTS_DIR = process.env.PROJECT_CYCLE_TIME_RESULTS_DIR
  ?? process.env.JOB_RESULTS_DIR
  ?? path.resolve(__dirname, '..', '..', 'playwright-screenshots', 'project-cycle-time-panel');

const project = {
  id: PROJECT_ID,
  displayName: PROJECT_NAME,
  shortCode: 'CYC',
  workspaceId: 'WS-CYC',
  storageLocation: '/mock/tasks/cycle-demo',
  rootPath: '/mock/repos/cycle-demo',
  repositoryPath: '/mock/repos/cycle-demo',
  sortOrder: 0,
  archived: false,
  urls: [],
};

function aggregate(
  stage: string,
  label: string,
  kind: 'stage' | 'rollup' | 'count',
  count: number,
  p50: number | null,
  highlighted = false,
) {
  return {
    stage, label, kind, unit: kind === 'count' ? 'count' : 'seconds', highlighted, count,
    p50, p90: p50 === null ? null : p50 * 2.5, max: p50 === null ? null : p50 * 4, mean: p50, total: (p50 ?? 0) * count,
  };
}

function row(key: string, completedAt: string, lead: number, gate: number, integration: number, outcome: string | null) {
  const queue = 600;
  const coding = 3600;
  const human = lead - queue - coding - gate - integration - 300;
  return {
    taskId: key.toLowerCase(),
    taskKey: key,
    title: `${key} mocked delivery`,
    terminalState: '7-archive',
    watchPath: project.storageLocation,
    createdAt: '2026-08-18T08:00:00Z',
    firstClaimedAt: '2026-08-18T08:10:00Z',
    completedAt,
    completionSource: 'ledger',
    completionKind: 'first',
    reAcceptanceArtefacts: 0,
    stages: {
      preparation: 0, queueWait: queue, coding, reviewWait: 300, testGate: gate, reviewOther: 0,
      integration, humanReview: human, unattributed: 0,
    },
    reviewRunSeconds: gate + integration,
    leadTimeSeconds: lead,
    cycleTimeSeconds: lead - queue,
    episodeSeconds: lead,
    machineCycleSeconds: coding + gate + integration + 900,
    activeSeconds: coding + gate + integration,
    resourceWaitSeconds: 900,
    systemHoldSeconds: 300,
    humanWaitSeconds: human,
    dependencyWaitSeconds: 0,
    largestResource: 'reviewSlot',
    episodeTokens: 12_500_000,
    episodeCostUsd: 5.17,
    episodeCalls: 5,
    episodeUnpricedCalls: 0,
    codingRuns: 1,
    reviewRounds: 1,
    bounceRounds: 0,
    integrationAttempts: outcome ? 1 : 0,
    integrationOutcome: outcome,
    integrationStage: outcome ? 'pre-human-review' : null,
    dataGaps: [],
    backwardTransitions: gate > 2000 ? 2 : 0,
    transitions: gate > 2000 ? taskTransitions() : [
      { at: completedAt, from: key === 'CYC-1' ? '5e-escalated' : '5-human-review', to: '6-completed' },
    ],
  };
}

function transitionSummary(n: number) {
  return {
    totalTransitions: 4 * n + 2,
    backwardTransitions: 2,
    tasksWithBackwardTransitions: 1,
    lanes: ['2-ready', '3-progress', '4-auto-review', '5-human-review', '6-completed'],
    cells: [
      { from: '2-ready', to: '3-progress', count: n + 2, direction: 'forward' },
      { from: '3-progress', to: '4-auto-review', count: n + 2, direction: 'forward' },
      { from: '4-auto-review', to: '2-ready', count: 2, direction: 'backward' },
      { from: '4-auto-review', to: '5-human-review', count: n, direction: 'forward' },
      { from: '5-human-review', to: '6-completed', count: n, direction: 'forward' },
    ],
    laneDwell: [
      { lane: '2-ready', stays: n + 2, p50Seconds: 600, p90Seconds: 1200, maxSeconds: 1800, totalSeconds: 6000 },
      { lane: '3-progress', stays: n + 2, p50Seconds: 3600, p90Seconds: 5400, maxSeconds: 7200, totalSeconds: 20_000 },
      { lane: '4-auto-review', stays: n + 2, p50Seconds: 900, p90Seconds: 2400, maxSeconds: 3000, totalSeconds: 8000 },
      { lane: '5-human-review', stays: n, p50Seconds: 30_000, p90Seconds: 40_000, maxSeconds: 50_000, totalSeconds: 120_000 },
    ],
    bounceCauses: [
      { cause: 'gate-failure', label: 'Build/test gate failed', count: 2, tasks: 1, reworkKnown: 2, reworkP50Seconds: 2400, reworkP90Seconds: 3000, reworkTotalSeconds: 5400, details: [{ outcome: 'build-test-gate-fail', count: 2 }] },
    ],
    topLoops: [
      { taskId: 'cyc-2', taskKey: 'CYC-2', title: 'CYC-2 mocked delivery', watchPath: project.storageLocation, backwardTransitions: 2, leadTimeSeconds: 52_000, causes: [{ outcome: 'gate-failure', count: 2 }] },
    ],
  };
}

function taskTransitions() {
  const t = (at: string, from: string, to: string, direction: string, cause: string, dwell: number, detail: string | null = null, rework: number | null = null) => ({
    at, from, to, direction, dwellSeconds: dwell, actor: direction === 'backward' ? 'system' : 'remote-runner:r',
    actorKind: direction === 'backward' ? 'system' : 'runner', cause, causeDetail: detail, attemptId: null, reworkSeconds: rework,
  });
  return [
    t('2026-08-18T08:10:00Z', '2-ready', '3-progress', 'forward', 'claimed', 600),
    t('2026-08-18T09:10:00Z', '3-progress', '4-auto-review', 'forward', 'delivered', 3600),
    t('2026-08-18T09:25:00Z', '4-auto-review', '2-ready', 'backward', 'gate-failure', 900, 'build-test-gate-fail', 2400),
    t('2026-08-18T09:26:00Z', '2-ready', '3-progress', 'forward', 'claimed', 60),
    t('2026-08-18T10:05:00Z', '3-progress', '4-auto-review', 'forward', 'delivered', 2340),
    t('2026-08-18T10:55:00Z', '4-auto-review', '2-ready', 'backward', 'gate-failure', 3000, 'build-test-gate-fail', 3000),
    t('2026-08-18T10:56:00Z', '2-ready', '3-progress', 'forward', 'claimed', 60),
    t('2026-08-18T11:45:00Z', '3-progress', '4-auto-review', 'forward', 'delivered', 2940),
    t('2026-08-18T12:00:00Z', '4-auto-review', '5-human-review', 'forward', 'review-verdict', 900, 'Merged'),
    t('2026-08-21T10:00:00Z', '5-human-review', '6-completed', 'forward', 'accepted', 252_000),
  ];
}

function payload(window: string) {
  const tasks = window === '7d'
    ? [
      row('CYC-3', '2026-08-22T10:00:00Z', 40_000, 1200, 120, 'Merged'),
      row('CYC-2', '2026-08-21T10:00:00Z', 52_000, 2400, 0, null),
      row('CYC-1', '2026-08-20T10:00:00Z', 30_000, 600, 90, 'Merged'),
    ]
    : [
      row('CYC-3', '2026-08-22T10:00:00Z', 40_000, 1200, 120, 'Merged'),
      row('CYC-2', '2026-08-21T10:00:00Z', 52_000, 2400, 0, null),
      row('CYC-1', '2026-08-20T10:00:00Z', 30_000, 600, 90, 'Merged'),
      row('CYC-0', '2026-08-01T10:00:00Z', 90_000, 3000, 300, 'Conflict'),
    ];
  const n = tasks.length;
  return {
    project: PROJECT_NAME,
    projectId: PROJECT_ID,
    shortCode: 'CYC',
    window,
    capturedAt: '2026-08-23T12:00:00Z',
    since: window === 'all' ? null : '2026-08-16T12:00:00Z',
    coverage: {
      tasksInProject: n + 3, tasksTerminal: n + 1, tasksInWindow: n,
      excludedNoCompletionTimestamp: 1, excludedInFlight: 2,
      tasksWithoutLedger: 0, tasksWithLaneEntryCompletion: 0,
      reAcceptanceArtefactsInWindow: 1,
    },
    flow: [
      aggregate('machineCycle', 'Machine cycle', 'rollup', n, 4800),
      aggregate('active', 'Active', 'rollup', n, 3600),
      aggregate('resourceWait', 'Resource wait', 'rollup', n, 1200),
      aggregate('humanWait', 'Human wait', 'rollup', n, 7200),
      aggregate('dependencyWait', 'Dependency wait', 'rollup', 0, null),
      aggregate('systemHold', 'System hold', 'rollup', n, 300),
      aggregate('tokensPerCard', 'Tokens per card', 'rollup', n, 12_500_000),
      aggregate('costPerCardUsd', 'Cost per card', 'rollup', n, 5.17),
    ],
    steps: [{ id: 'coding', label: 'Coding', class: 'active', duration: aggregate('coding', 'Coding', 'rollup', n, 3600),
      tokens: 1_500_000_000, costUsd: 42.5, unpricedCalls: 1, costPerCardP50Usd: 5.17,
      shareOfMachineCycle: null, excluded: false }],
    resources: [{ id: 'reviewSlot', label: 'Review slot', class: 'resourceWait',
      duration: aggregate('reviewSlot', 'Review slot', 'rollup', n, 1200), tokens: 0, costUsd: 0,
      unpricedCalls: 0, costPerCardP50Usd: 0, shareOfMachineCycle: 0.25, excluded: false }],
    throughputPerDay: [{ day: '2026-08-22T00:00:00Z', delivered: 3, machineDone: 2,
      completed: n, reAcceptanceArtefacts: 1 }],
    aggregates: [
      aggregate('preparation', 'Preparation', 'stage', 0, null),
      aggregate('queueWait', 'Queue wait', 'stage', n, 600),
      aggregate('coding', 'Coding run', 'stage', n, 3600),
      aggregate('reviewWait', 'Post-processing wait', 'stage', n, 300),
      aggregate('testGate', 'Build/test gate', 'stage', n, 1200, true),
      aggregate('reviewOther', 'Review aspects and decision', 'stage', 0, null),
      aggregate('integration', 'Integration', 'stage', n - 1, 120, true),
      aggregate('humanReview', 'Human review', 'stage', n, 30_000),
      aggregate('unattributed', 'Unattributed', 'stage', 0, null),
      aggregate('reviewRun', 'Review run', 'rollup', n, 1320),
      aggregate('leadTime', 'Lead time', 'rollup', n, 40_000),
      aggregate('cycleTime', 'Cycle time', 'rollup', n, 39_400),
      aggregate('codingRuns', 'Coding runs', 'count', n, 1),
      aggregate('reviewRounds', 'Review rounds', 'count', n, 1),
      aggregate('bounceRounds', 'Bounce rounds', 'count', n, 0),
      aggregate('integrationAttempts', 'Integration attempts', 'count', n, 1),
    ],
    integrationOutcomes: [{ outcome: 'Merged', count: 2 }, { outcome: 'none', count: 1 }],
    integrationLane: integrationLaneFixture(),
    transitions: transitionSummary(n),
    tasks,
  };
}

async function json(route: Route, body: unknown): Promise<void> {
  await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

async function installRoutes(page: Page): Promise<void> {
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page);
  await page.route(/\/api\/projects\/[^/]+\/milestones(?:\?|$)/, route => json(route, {
    summary: { unreadCount: 0 }, milestones: [],
  }));
  // The shared usage header expects an object; keep it inert for this panel fixture.
  await page.route('**/api/usage/cockpit**', route => route.fulfill({ status: 503,
    contentType: 'application/json', body: '{}' }));
  await page.route('**/api/v1/studio/auth/status', route => json(route, {
    profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
  }));
  await page.route('**/api/v1/workspaces**', route => json(route, [{
    id: 'WS-CYC', displayName: 'Cycle Workspace', sortOrder: 0, isDefault: true, projects: [project],
  }]));
  await page.route('**/api/watch-paths**', route => json(route, [{
    name: PROJECT_NAME, path: project.storageLocation, rootPath: project.rootPath,
  }]));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
    failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [],
    escalated: [], review: [], completed: [], archive: [],
  }));
  await page.route(/\/api\/v1\/studio\/runner\/status(?:\?|$)/, route => json(route, { projects: {} }));
  await page.route('**/api/cli/quota**', route => json(route, {
    at: '2026-08-23T12:00:00Z', ttlSeconds: 600, snapshots: [],
  }));
  await page.route('**/api/cli/usage**', route => json(route, {
    at: '2026-08-23T12:00:00Z', sessions: [],
  }));
  await page.route('**/api/cli/maintenance-model', route => json(route, {
    cliType: 'claude', model: 'claude-sonnet-5', thinkingLevel: null,
  }));
  await page.route(/\/api\/projects\/[^/]+\/workbenches(?:\?|$)/, route => json(route, {
    projectName: PROJECT_NAME, items: [], count: 0, historyCount: 0,
  }));
  await page.route(/\/api\/projects\/[^/]+\/cycle-time(?:\?|$)/, route => {
    const url = new URL(route.request().url());
    return json(route, payload(url.searchParams.get('window') ?? '7d'));
  });
  await page.route('**/api/cycle-time/run-time/daily-use**', route => json(route, {
    since: '2026-11-01', until: '2026-12-01', machines: [], days: [],
  }));
  await page.route(/\/api\/projects\/[^/]+\/cycle-time\/run-time(?:\?|$)/, route => {
    const url = new URL(route.request().url());
    return json(route, { ...runTimeFixture(), window: url.searchParams.get('window') ?? '7d' });
  });
  await page.route(/\/api\/projects\/[^/]+\/cycle-time\/run-time\/cards(?:\?|$)/, route => {
    const url = new URL(route.request().url());
    return json(route, { ...runTimeCardsFixture(), window: url.searchParams.get('window') ?? '7d' });
  });
  await page.route(/\/api\/projects\/[^/]+\/cycle-time\/run-time\/docs-only(?:\?|$)/, route => {
    const url = new URL(route.request().url());
    return json(route, { ...runTimeDocsOnlyFixture(), window: url.searchParams.get('window') ?? '7d' });
  });
  await page.route(/\/api\/projects\/[^/]+\/cycle-time\/run-time\/tasks\/[^/?]+(?:\?|$)/, route => {
    const key = decodeURIComponent(route.request().url().split('/run-time/tasks/')[1].split('?')[0]);
    return json(route, { project: PROJECT_NAME, taskKey: key, capturedAt: '2026-12-06T12:00:00Z', attempts: taskRunTime(key) });
  });
  await page.route(/\/api\/projects\/[^/]+\/cycle-time\/tasks\/[^/?]+(?:\?|$)/, route => {
    const key = decodeURIComponent(route.request().url().split('/cycle-time/tasks/')[1].split('?')[0]);
    const task = payload('all').tasks.find(t => t.taskKey === key);
    if (!task) return route.fulfill({ status: 404, contentType: 'application/json', body: JSON.stringify({ error: 'unknown' }) });
    return json(route, { project: PROJECT_NAME, capturedAt: '2026-08-23T12:00:00Z', task: { ...task,
      segments: [{ class: 'active', step: 'coding', resource: null, kind: null,
        start: '2026-08-18T08:10:00Z', end: '2026-08-18T09:10:00Z', seconds: 3600,
        executor: 'agent-runner-01', attemptId: 'run_1', tokens: 12_500_000,
        costUsd: 5.17, calls: 1, unpricedCalls: 0 }], transitions: taskTransitions() } });
  });
}

test.beforeEach(async ({ page }) => {
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  await installRoutes(page);
  await page.addInitScript(() => {
    localStorage.removeItem('atp.studio.tabs.v1');
  });
});

test('Insights shows and filters completed journeys without a project rail', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const request = page.waitForRequest(request => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/cycle-time') && url.searchParams.get('detail') === 'transitions';
  });
  await page.goto(`/#/projects/${PROJECT_ID}/cycle-time`);
  await request;
  const panel = page.getByTestId('project-cycle-time-panel');
  await expect(panel.getByRole('heading', { name: 'Task journeys', exact: true })).toBeVisible();
  await expect(page.getByTestId('project-shell-rail')).toHaveCount(0);
  await expect(page.getByTestId('studio-project-picker-trigger')).toContainText(PROJECT_NAME);
  const kpis = panel.getByTestId('journey-kpis');
  await expect(kpis.locator('.studio-metric')).toHaveCount(5);
  await expect(kpis.getByText('Lead time median')).toBeVisible();
  await expect(kpis.locator('.studio-metric__value').nth(1)).toHaveText('11.1h');

  const distribution = panel.getByTestId('journey-distribution');
  const gate = distribution.locator('[data-stage="testGate"]');
  await expect(gate).toContainText('10m–40m');
  await expect(gate.getByRole('img')).toHaveAccessibleName('P10 10m, P25 10m, median 20m, P75 40m, P90 40m');
  await expect(distribution.locator('[data-stage="queueWait"]')).toContainText('100%');
  await expect(distribution.locator('[data-stage="coding"] td').last()).toHaveText('–');
  await expect(panel.getByTestId('journey-ribbon').locator('[data-stage]')).toHaveCount(6);

  const medianMark = gate.locator('.journeys__median');
  const linearPosition = await medianMark.evaluate(el => (el as HTMLElement).style.left);
  await panel.getByRole('button', { name: 'Log', exact: true }).click();
  await expect(distribution).toHaveAttribute('data-scale', 'log');
  expect(await medianMark.evaluate(el => (el as HTMLElement).style.left)).not.toBe(linearPosition);

  const metric = panel.getByRole('group', { name: 'Metric', exact: true });
  await metric.getByRole('button', { name: 'Active', exact: true }).click();
  await expect(kpis.getByText('Active median')).toBeVisible();
  await expect(kpis.locator('.studio-metric__value').nth(1)).toHaveText('1.4h');

  const pathFilter = panel.getByRole('group', { name: 'Path', exact: true });
  await pathFilter.getByRole('button', { name: 'Loops' }).click();
  await expect(gate).toContainText('1 card');
  await expect(gate.getByRole('img')).toHaveAccessibleName('P10 40m, P25 40m, median 40m, P75 40m, P90 40m');
  await pathFilter.getByRole('button', { name: 'Escalated' }).click();
  await expect(gate.getByRole('img')).toHaveAccessibleName('P10 10m, P25 10m, median 10m, P75 10m, P90 10m');
  await pathFilter.getByRole('button', { name: '1-pass' }).click();
  await expect(gate.getByRole('img')).toHaveAccessibleName('P10 20m, P25 20m, median 20m, P75 20m, P90 20m');
  await pathFilter.getByRole('button', { name: 'All', exact: true }).click();

  await panel.getByRole('button', { name: 'Compare before vs after' }).click();
  await expect(panel.getByText('Choose a change date', { exact: false })).toBeVisible();
  await panel.getByLabel('Change date (UTC)').fill('2026-08-21');
  const comparison = panel.getByTestId('journey-comparison');
  await expect(comparison.getByRole('row', { name: /^Before/ })).toContainText('1.2h');
  await expect(comparison.getByRole('row', { name: /^On or after/ })).toContainText('1.5h');
  await panel.getByRole('group', { name: 'Change period' }).getByRole('button', { name: 'Before', exact: true }).click();
  await expect(gate).toContainText('1 card');
  await panel.getByRole('group', { name: 'Change period' }).getByRole('button', { name: 'All dates' }).click();
  await panel.getByRole('button', { name: 'Compare before vs after' }).click();
  await panel.getByLabel('Change date (UTC)').fill('');
  await metric.getByRole('button', { name: 'Lead time' }).click();
  await expect(panel.getByTestId('journey-comparison')).toHaveCount(0);

  await panel.getByRole('heading', { name: 'Task journeys', exact: true }).evaluate(el => el.scrollIntoView({ block: 'center' }));
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    const shot = path.join(RESULTS_DIR, `insights-1440x900-${theme}-mocked.png`);
    await page.screenshot({ path: shot, animations: 'disabled' });
    await testInfo.attach(`insights-${theme}`, { path: shot, contentType: 'image/png' });
  }
  expect(errors).toEqual([]);
});

test('cycle time rail renders aggregates, composition, drill-down, and both themes', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1600, height: 1400 });
  await page.goto(`/#/projects/${PROJECT_ID}/cycle-time`);
  const panel = page.getByTestId('project-cycle-time-panel');
  await expect(panel).toBeVisible({ timeout: 20_000 });

  await expect(page.getByTestId('cycle-time-window-7d')).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('cycle-time-summary')).toContainText('3 tasks completed');
  await expect(page.getByTestId('flow-overview')).toBeVisible();
  await expect(page.getByTestId('flow-overview')).toContainText('12.5M');
  await expect(page.getByTestId('flow-steps')).toContainText('1.5B');
  await expect(page.getByTestId('flow-resources')).toContainText('Review slot');
  await page.getByTestId('cycle-time-lane-toggle').click();

  const segments = page.locator('[data-testid="journey-ribbon"] [data-stage]');
  await expect(segments).toHaveCount(6);
  expect(await segments.evaluateAll(els => els.map(e => e.getAttribute('data-stage')))).toEqual([
    'queueWait', 'coding', 'reviewWait', 'testGate', 'integration', 'humanReview',
  ]);

  const gateRow = page.locator('[data-testid="cycle-time-stages"] tr[data-stage="testGate"]');
  await expect(gateRow).toContainText('Build/test gate');
  await expect(gateRow).toContainText('20m');
  await expect(page.locator('[data-testid="cycle-time-stages"] tr[data-stage="integration"]')).toContainText('2m');
  await expect(page.locator('[data-testid="cycle-time-stages"] tr[data-stage="leadTime"]')).toContainText('11.1h');
  await expect(page.getByTestId('cycle-time-outcomes')).toContainText('Merged 2');

  const keys = page.locator('[data-testid="cycle-time-tasks"] > tbody > tr[data-task-key]:not(.cyc__expansion)');
  await expect.poll(() => keys.evaluateAll(els => els.map(e => e.getAttribute('data-task-key')))).toEqual(['CYC-3', 'CYC-2', 'CYC-1']);
  await page.getByTestId('cycle-time-sort-testGate').click();
  await expect.poll(() => keys.evaluateAll(els => els.map(e => e.getAttribute('data-task-key')))).toEqual(['CYC-2', 'CYC-3', 'CYC-1']);
  await page.getByTestId('cycle-time-sort-testGate').click();
  await expect.poll(() => keys.evaluateAll(els => els.map(e => e.getAttribute('data-task-key')))).toEqual(['CYC-1', 'CYC-3', 'CYC-2']);

  // Lane transitions: bounce causes, matrix with a backward cell, dwell, loops, and the per-task history.
  await expect(page.getByTestId('cycle-time-transitions-summary')).toContainText('2 backward');
  await expect(page.locator('[data-testid="cycle-time-bounce-causes"] tr[data-cause="gate-failure"]')).toContainText('40m');
  const backwardCell = page.locator('[data-testid="cycle-time-matrix"] tr[data-from="4-auto-review"] td[data-to="2-ready"]');
  await expect(backwardCell).toHaveClass(/ctt__cell--backward/);
  await expect(backwardCell).toContainText('2');
  await expect(page.locator('[data-testid="cycle-time-matrix"] tr[data-from="2-ready"] td[data-to="3-progress"]')).toHaveAttribute('data-count', '5');
  await expect(page.locator('[data-testid="cycle-time-top-loops"] tr[data-task-key="CYC-2"]')).toContainText('gate-failure 2');

  await page.getByTestId('cycle-time-expand-CYC-2').click();
  const history = page.getByTestId('cycle-time-task-transitions-CYC-2');
  await expect(history).toBeVisible();
  const laneRows = history.locator('table:not([data-testid="cycle-time-task-segments"]) tbody tr');
  await expect(laneRows).toHaveCount(10);
  await expect(history.getByTestId('cycle-time-task-segments')).toContainText('agent-runner-01');
  await expect(history.locator('table:not([data-testid="cycle-time-task-segments"]) tbody tr[data-direction="backward"]')).toHaveCount(2);
  await expect(laneRows.nth(2)).toContainText('build-test-gate-fail');

  await setTheme(page, 'light');
  const light = path.join(RESULTS_DIR, 'project-cycle-time--7d--light--mocked.png');
  await panel.getByRole('heading', { name: 'Throughput & cycle time', exact: true }).scrollIntoViewIfNeeded();
  await page.screenshot({ path: light });
  await testInfo.attach('project-cycle-time--7d--light', { path: light, contentType: 'image/png' });
  const transitionsLight = path.join(RESULTS_DIR, 'project-cycle-time--transitions--light--mocked.png');
  await page.getByTestId('cycle-time-transitions').screenshot({ path: transitionsLight });
  await testInfo.attach('project-cycle-time--transitions--light', { path: transitionsLight, contentType: 'image/png' });

  await page.getByTestId('cycle-time-window-all').click();
  await expect(page.getByTestId('cycle-time-window-all')).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('cycle-time-summary')).toContainText('4 tasks completed');
  await expect(page.getByTestId('cycle-time-summary')).toContainText('All time');
  await expect(keys).toHaveCount(4);

  await setTheme(page, 'dark');
  const dark = path.join(RESULTS_DIR, 'project-cycle-time--all--dark--mocked.png');
  await panel.getByRole('heading', { name: 'Throughput & cycle time', exact: true }).scrollIntoViewIfNeeded();
  await page.screenshot({ path: dark });
  await testInfo.attach('project-cycle-time--all--dark', { path: dark, contentType: 'image/png' });
  const transitionsDark = path.join(RESULTS_DIR, 'project-cycle-time--transitions--dark--mocked.png');
  await page.getByTestId('cycle-time-transitions').screenshot({ path: transitionsDark });
  await testInfo.attach('project-cycle-time--transitions--dark', { path: transitionsDark, contentType: 'image/png' });

  const dayRequest = page.waitForRequest(request => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/cycle-time') && url.searchParams.get('window') === '1d';
  });
  await page.getByTestId('cycle-time-window-1d').click();
  await dayRequest;
  await expect(page.getByTestId('cycle-time-window-1d')).toHaveAttribute('aria-pressed', 'true');
});

test('run time section shows shares, hours per day, checks, host load, builds and waits per card in both themes and on a phone', async ({ page }, testInfo) => {
  const errors: string[] = [];
  page.on('pageerror', err => errors.push(err.message));
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.text());
  });
  page.on('requestfailed', request => {
    if (request.failure()?.errorText !== 'net::ERR_ABORTED') errors.push(request.url());
  });
  await page.route('**/api/usage/cockpit**', route => json(route, {}));
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto(`/#/projects/${PROJECT_ID}/cycle-time`);
  const section = page.getByTestId('cycle-time-run-time');
  await expect(section).toBeVisible({ timeout: 20_000 });

  await expect(page.getByTestId('run-time-coverage')).toContainText('983');
  const resources = section.getByTestId('run-time-resources');
  const coding = resources.getByRole('rowgroup').filter({ hasText: 'Coding' });
  await expect(coding).toContainText('940 / 983');
  await expect(coding).toContainText('6.4 GiB');
  const review = resources.getByRole('rowgroup').filter({ hasText: '602 / 975' });
  await expect(review).toContainText('421 s');
  await expect(review).toContainText('601 / 975');
  await expect(review).toContainText('4.0 GiB');
  const unknown = resources.getByRole('rowgroup').filter({ hasText: '0 / 25' });
  await expect(unknown.getByRole('cell', { name: 'No readings' })).toHaveCount(2);
  await expect(section.locator('[data-metric="coding-model"] strong')).toHaveText('14.3 %');
  await expect(section.locator('[data-metric="integration-median"] strong')).toHaveText('7.2 min');
  const codingSegments = section.locator('[data-testid="run-time-shares"] [data-kind="coding"] .rts__segment');
  expect(await codingSegments.evaluateAll(els => els.map(e => e.getAttribute('data-category'))))
    .toEqual(['build', 'tests', 'lintGuards', 'e2e', 'other', 'model']);
  await expect(page.locator('[data-testid="run-time-check-table"] tr[data-check="agent-check build"][data-host="all"]')).toContainText('43.0 %');
  await expect(page.locator('[data-testid="run-time-load-table"] tr[data-bucket="above-8x"]')).toContainText('55.0 %');
  await expect(page.locator('[data-testid="run-time-days-table"] tbody tr')).toHaveCount(7);
  await page.getByTestId('run-time-days-review').click();
  await expect(page.locator('[data-testid="run-time-days-table"] thead')).toContainText('Workspace preparation');
  await page.getByTestId('run-time-days-coding').click();

  // Follow-up: CPU waiting, builds per card by stage, and waits next to run time.
  await expect(section.locator('[data-metric="high-load"] strong')).toHaveText('52.3 %');
  await expect(page.locator('[data-testid="run-time-load-pressure-table"] tr[data-source="coding"][data-category="all"]')).toContainText('52.3 %');
  await expect(page.locator('[data-testid="run-time-builds-table"] tr[data-stage="coding"]')).toContainText('1522');
  await expect(page.locator('[data-testid="run-time-waits-table"] tr[data-wait="reviewSlot"]')).toContainText('5.9 h');
  await expect(page.locator('[data-testid="run-time-card-days-table"] tbody tr')).toHaveCount(6);
  await expect(page.locator('[data-testid="run-time-card-table"] tbody tr')).toHaveCount(25);

  // AGT-4771: documentation-only cards with the two largest time sinks.
  await expect(page.locator('[data-testid="run-time-docs-only-cards"] tbody tr')).toHaveCount(3);
  await expect(section.locator('[data-metric="sinks"] strong')).toHaveText('Ready before claim, Coding round');
  await expect(page.locator('[data-testid="run-time-docs-only-stages"] tr.rtd__largest')).toHaveCount(2);

  // The drill-down row carries the card's own attempts.
  await page.getByTestId('cycle-time-expand-CYC-2').click();
  await expect(page.locator('[data-testid="task-run-time"][data-task-key="CYC-2"] tbody tr')).toHaveCount(2);

  // The section scrolls inside the project pane: grow the viewport to its height so one capture holds it.
  const shoot = async (width: number, name: string) => {
    await page.setViewportSize({ width, height: 900 });
    const height = await section.evaluate(el => el.scrollHeight);
    await page.setViewportSize({ width, height: Math.min(8000, height + 800) });
    await section.evaluate(el => el.scrollIntoView({ block: 'start' }));
    const metrics = await resources.evaluate(el => {
      const area = el.parentElement!;
      const panel = el.closest<HTMLElement>('[data-testid="cycle-time-run-time"]')!;
      const widths = [...el.querySelectorAll('th,td')].map(cell => cell.scrollWidth - cell.clientWidth);
      return {
        width: area.clientWidth,
        pageOverflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
        sectionOverflow: panel.scrollWidth - panel.clientWidth,
        tableOverflow: area.scrollWidth - area.clientWidth,
        cellOverflow: Math.max(...widths),
      };
    });
    await testInfo.attach(`${name}--bounds`, { body: JSON.stringify(metrics), contentType: 'application/json' });
    expect(metrics.sectionOverflow).toBeLessThanOrEqual(1);
    expect(metrics.tableOverflow).toBeLessThanOrEqual(1);
    expect(metrics.pageOverflow).toBeLessThanOrEqual(1);
    expect(metrics.cellOverflow).toBeLessThanOrEqual(1);
    const shot = path.join(RESULTS_DIR, `${name}.png`);
    await section.screenshot({ path: shot });
    await testInfo.attach(name, { path: shot, contentType: 'image/png' });
  };
  for (const width of [1280, 390]) {
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      await shoot(width, `project-cycle-time--run-time--${width}--${theme}--mocked`);
    }
  }
  expect(errors).toEqual([]);
});

test('integration lane section splits the time after coding and names what held the longest waits', async ({ page }, testInfo) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  await page.setViewportSize({ width: 1400, height: 900 });
  await page.goto(`/#/projects/${PROJECT_ID}/cycle-time`);
  const section = page.getByTestId('integration-lane');
  await expect(section).toBeVisible({ timeout: 20_000 });

  await expect(section.locator('[data-metric="lane-wait-median"] strong')).toHaveText('1h');
  await expect(section.locator('[data-metric="lane-wait-p90"] strong')).toHaveText('2.5h');
  expect(await section.locator('[data-testid="integration-lane-parts"] tbody tr').evaluateAll(rows =>
    rows.map(row => row.getAttribute('data-part')))).toEqual(['reviewSlotWait', 'reviewRuns', 'laneWait', 'ownCheck', 'mergePush']);
  await expect(section.locator('tr[data-reason="otherDelivery"]')).toContainText('Another delivery is checked');
  await expect(section.locator('tr[data-reason="notRecorded"]')).toContainText('Reason not recorded');
  await expect(section.locator('tr[data-task="AGT-5301"] [data-testid="integration-lane-holder"]')).toContainText('AGT-5299');
  await expect(section.locator('tr[data-task="AGT-5310"] [data-testid="integration-lane-holder"]')).toContainText('repair AGT-5312');

  const shoot = async (width: number, name: string) => {
    await page.setViewportSize({ width, height: 900 });
    const height = await section.evaluate(el => el.scrollHeight);
    await page.setViewportSize({ width, height: Math.min(8000, height + 800) });
    await section.evaluate(el => el.scrollIntoView({ block: 'start' }));
    const shot = path.join(RESULTS_DIR, `${name}.png`);
    await section.screenshot({ path: shot, animations: 'disabled' });
    await testInfo.attach(name, { path: shot, contentType: 'image/png' });
  };
  for (const width of [1400, 390]) {
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await shoot(width, `project-cycle-time--integration-lane--${width}--${theme}--mocked`);
      const overflow = await section.evaluate(el => el.scrollWidth - el.clientWidth);
      expect(overflow).toBeLessThanOrEqual(1);
    }
  }
  expect(pageErrors).toEqual([]);
});

function taskRunTime(key: string) {
  if (key !== 'CYC-2') return [];
  const attempt = (id: string, kind: 'coding' | 'review', startedAt: string, categories: Record<string, number>) => ({
    kind, attemptId: id, taskKey: key, startedAt, finishedAt: startedAt, finished: true,
    host: kind === 'coding' ? 'agent-runner-01' : 'kori-docker', cli: kind === 'coding' ? 'codex' : null,
    model: 'gpt-5.5', thinkingLevel: kind === 'coding' ? 'high' : null, outcome: kind === 'coding' ? 'SuccessfulCompletion' : 'Pass',
    wallSeconds: Object.values(categories).reduce((a, b) => a + b, 0), categories, hasCommandEvents: true, commandCount: 9,
    commandUnionSeconds: 1500, commandSumSeconds: 1600, aspectUnionSeconds: kind === 'review' ? 24 : null,
    preparationSeconds: 40, cpuSeconds: 1800, cpuQuotaPercent: 300, aspects: null,
    checks: [{ name: 'agent-check build', category: 'build', startedAt, seconds: 900, exitCode: 0, timedOut: false,
      finished: true, failed: false, load1: 20, cpuCores: 12 }],
  });
  return [
    attempt('rev_7', 'review', '2026-08-19T10:00:00Z', { preparation: 60, build: 450, tests: 300, model: 30 }),
    attempt('run_7', 'coding', '2026-08-19T08:00:00Z', { build: 900, tests: 600, lintGuards: 300, model: 600 }),
  ];
}

test('Daily use in the run time report', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.text());
  });
  page.on('requestfailed', request => {
    if (request.failure()?.errorText !== 'net::ERR_ABORTED') errors.push(request.url());
  });
  await page.route('**/api/usage/cockpit**', route => json(route, {}));
  await page.emulateMedia({ reducedMotion: 'reduce' });
  const machine = { id: 'builder', name: 'Build server' };
  const gib = 2 ** 30;
  const cpu = [26, 34, 30, 48, 41, 52, 33, 38, 27, 29, 48, 50, 0, 0, 32, 54, 51, 65, 40, 32, 39, 51, 56, 49, 61, 58, 64, 69, 46, 52];
  const values = (median: number) => ({ count: 8, median, p90: median * 1.4, max: median * 1.8 });
  await page.route('**/api/cycle-time/run-time/daily-use**', route => json(route, {
    since: new URL(route.request().url()).searchParams.get('period') === '90d' ? '2026-09-02' : '2026-11-01',
    until: '2026-12-01', machines: [machine, { id: 'test', name: 'Test server' }],
    days: cpu.flatMap((mean, i) => mean ? [{
      day: '2026-11-' + String(i + 1).padStart(2, '0'), machine,
      host: {
        hours: i === 14 ? 6 : 24, cpuMean: mean, cpuP95: mean + 10, cpuMax: mean + 18, load1: 5.2,
        memoryMeanBytes: (7 + mean / 3) * gib, memoryMaxBytes: (10 + mean / 3) * gib, slotsMean: 2.4, slotsMax: 4,
      },
      runs: ['coding', 'review'].map((kind, k) => ({
        kind, total: 10, measured: 8, cgroup: 6, processTree: 2,
        cores: values((mean + k) / 30), peakBytes: values((mean + k) * gib / 15),
      })),
    }] : []),
  }));
  await page.goto(`/#/projects/${PROJECT_ID}/cycle-time`);
  const daily = page.getByTestId('daily-use');
  await expect(daily.getByRole('heading', { name: 'Daily use', exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(daily.getByRole('table')).toHaveCount(2);
  await expect(daily.locator('[data-date="2026-11-13"] i')).toHaveCount(0);
  await expect(daily.getByText(/2 sampled/).first()).toBeVisible();
  const cpuDays = daily.getByRole('group', { name: 'CPU by day' });
  const button = daily.getByRole('button', { name: 'Machine readings by day' });
  const readings = daily.getByRole('region', { name: 'Machine readings', exact: true });
  const reading = daily.getByTestId('daily-reading');
  const review: Record<string, string | number>[] = [];
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 1100 });
    const readingColours = new Set<string>();
    for (const theme of ['light', 'dark'] as const) {
      await setThemeThroughControl(page, theme);
      await setSettledTheme(page, theme);
      await cpuDays.getByRole('button', { name: /13 Nov 2026/ }).click();
      await expect(reading).toContainText('No machine readings');
      await page.keyboard.press('ArrowRight');
      await page.keyboard.press('ArrowRight');
      await expect(reading).toContainText('6 h covered');
      await expect(daily.getByRole('group', { name: 'Used memory by day' })
        .getByRole('button', { name: /15 Nov 2026/ })).toHaveAttribute('aria-current', 'date');
      await daily.evaluate(el => el.scrollIntoView({ block: 'start' }));
      const readingColour = await reading.evaluate(el => getComputedStyle(el).color);
      readingColours.add(readingColour);
      expect(await daily.evaluate(el => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
      await page.screenshot({ path: path.join(RESULTS_DIR, 'daily-use', `after-${width}-${theme}.png`) });
      await button.click();
      await expect(readings).toBeFocused();
      await expect(readings.getByRole('row', { name: /15 Nov 2026/ })).toBeInViewport();
      await expect(daily.getByRole('cell', { name: '6 h', exact: true })).toBeVisible();
      const bounds = await daily.evaluate(el => {
        const regions = Array.from(el.querySelectorAll<HTMLElement>('[role="region"]'));
        return {
          panelOverflow: el.scrollWidth - el.clientWidth,
          pageOverflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
          tableOverflow: Math.max(...regions.map(r => r.scrollWidth - r.clientWidth)),
          textOverflow: Math.max(...Array.from(el.querySelectorAll('td, th, h4, figcaption, p')).map(r => r.scrollWidth - r.clientWidth)),
        };
      });
      review.push({ width, theme, readingColour, ...bounds });
      expect(Math.max(...Object.values(bounds))).toBeLessThanOrEqual(1);
      await daily.evaluate(el => el.scrollIntoView({ block: 'start' }));
      await expect(readings.getByRole('row', { name: /15 Nov 2026/ })).toBeInViewport({ ratio: 1 });
      await page.screenshot({ path: path.join(RESULTS_DIR, 'daily-use', `readings-${width}-${theme}.png`) });
      await readings.press('End');
      await expect.poll(() => readings.evaluate(el => el.scrollTop)).toBeGreaterThan(0);
      await button.click();
      await expect(readings).toHaveCount(0);
    }
    expect(readingColours.size, 'The Daily use readout reflects both Studio themes').toBe(2);
  }
  await daily.getByRole('combobox').selectOption('test');
  await expect(daily.getByText('No CPU readings for this machine.')).toBeVisible();
  await daily.getByRole('button', { name: '90 days' }).click();
  await expect(daily.getByRole('combobox')).toHaveValue('test');
  await daily.getByRole('combobox').selectOption('builder');
  await expect(daily.getByRole('table', { name: 'Review runs by day' })).toBeVisible();
  await expect(cpuDays.getByRole('button')).toHaveCount(90);
  fs.writeFileSync(path.join(RESULTS_DIR, 'daily-use', 'capture.json'), JSON.stringify({
    review, errors, reducedMotion: await page.evaluate(() => matchMedia('(prefers-reduced-motion: reduce)').matches),
  }, null, 2));
  expect(errors).toEqual([]);
});

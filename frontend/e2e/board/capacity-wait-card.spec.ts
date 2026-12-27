import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * AGT-5481: a claimed run without a free sign-in shows its reason and start
 * time instead of a running state, and the Ready card behind it names the same
 * bottleneck. Fully mocked.
 */
const PROJECT = 'capacity-wait';
const WATCH_PATH = '/fixtures/capacity-wait';
const RESULTS_DIR = resolve(process.env['JOB_RESULTS_DIR'] ?? 'test-results', 'capacity-wait');
const SINCE = new Date(Date.now() - 4 * 60_000);
const NOW = new Date().toISOString();
const ALL_IN_USE = 'All Codex sign-ins on the connected hosts are in use.';

function card(id: string, state: string, title: string, extra: object) {
  return {
    id, key: id, displayKey: id, taskKey: `${WATCH_PATH}::${id}`, title, state, order: 1,
    agent: 'codex', cliType: 'codex', createdAt: SINCE.toISOString(), watchPath: WATCH_PATH, projectName: PROJECT,
    folderPath: `${WATCH_PATH}/${state}/${id}`, lastActivity: NOW, sessionName: null, model: 'gpt-5.6-codex',
    useOwnSession: null, lastUsage: null, execution: null, commit: null, commits: [], ownerClientId: null, tags: [],
    ...extra,
  };
}

const waiting = card('AGT-9001', '3-progress', 'Codex card whose run has no sign-in yet', {
  executionLocation: {
    state: 'remote-running', executionKind: 'remote', runnerId: 'runner-berlin', configuredRunnerId: 'runner-berlin',
    hostDisplayName: 'runner-berlin', startedAt: SINCE.toISOString(), lastHeartbeat: NOW, lastActivityAt: NOW,
    connectionState: 'connected', leaseState: 'active', trustReason: 'The task server holds a run lease.',
  },
  runActivity: { kind: 'no-active-run', attempt: 0 },
  liveStatus: {
    attempt: 1, activeStep: null, nextSteps: [{ stepId: 'core-agent-run', displayName: 'Agent run' }],
    queue: {
      kind: 'runner', state: 'capacity-wait', reasonCode: 'codex-sign-in-busy',
      reason: 'All Codex sign-ins on this host are in use.', since: SINCE.toISOString(),
    },
    latestEventAt: NOW,
  },
});
const ready = card('AGT-9002', '2-ready', 'Codex card that waits in Ready', {
  waitingReason: ALL_IN_USE,
  pickupHold: {
    mechanism: 'sign-in-wait', classification: 'satisfiable-soon', reason: ALL_IN_USE,
    sinceUtc: SINCE.toISOString(), ageSeconds: 240, unsatisfiable: false, resolutions: [],
  },
});

function json(route: Route, body: unknown) {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

/** The reads behind the opened card. */
function detailRead(task: typeof waiting | typeof ready, name: string, resource?: string): unknown {
  const text = { state: 'ready', text: 'Fixture brief.', originalBytes: 14 };
  const missing = { state: 'missing', originalBytes: 0 };
  switch (name) {
    case 'core': return {
      ...task, projectId: PROJECT, kind: 'task', taskType: 'chore', lane: task.state, mode: 'coding',
      state: 'ready', released: false, pendingIntent: false, enteredLaneAt: task.createdAt,
      coreVersion: '1', runtimeVersion: '1',
      pins: { modelExplicit: false, thinkingLevelExplicit: false, allowWebAccess: false, noBranchExpected: false },
      actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
      blocking: { dependencyBlocked: false, dependencyState: 'ready', dependencies: [], dependsOn: [], blockedBy: [] },
      runtime: task === waiting ? { location: 'remote', leaseState: 'active' } : { location: 'none', leaseState: 'none' },
      statusSummary: missing, prompt: text, timeline: { ...missing, events: [] },
    };
    case 'session-events': return { events: [], sessionChain: [] };
    case 'plan': return { hasPlan: false, source: null, snapshotCount: 0, activeItemId: null, items: [], unassignedSubActions: [] };
    case 'pipeline': return {
      pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
      execution: null, executions: [], config: {}, cost: null,
    };
    case 'runs': case 'run-facts': return {
      runCount: 0, firstStartedAt: null, lastActivityAt: null, hasActiveRun: false,
      runs: [], promptEntries: [], refinements: [], runnerEvents: [],
    };
    default: return {
      id: task.id, taskKey: task.taskKey, projectId: PROJECT, attemptId: null, coreVersion: '1', resource,
      version: '1', computedAt: NOW, state: 'ready', reason: null,
      data: resource === 'overview' ? task
        : resource === 'documents' ? { name: 'prompt.md', markdown: 'Fixture brief.', summaryState: null }
          : resource === 'review' ? { reviewProjection: null, evidence: [] }
            : resource === 'skills' ? { receipts: [] } : {},
    };
  }
}

async function openBoard(page: Page): Promise<void> {
  const grouped = {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [ready], progress: [waiting], failedPickup: [],
    codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
  };
  await page.addInitScript(() => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
    v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
  })));
  await page.route('**/api/**', route => {
    const url = route.request().url();
    const read = /\/tasks\/(AGT-900[12])\/(core|details\/([^/]+)|run-facts|session-events|plan|pipeline|runs)$/i.exec(new URL(url).pathname);
    if (read) return json(route, detailRead(read[1].toUpperCase() === waiting.id ? waiting : ready, read[2], read[3]));
    if (url.includes('/api/v1/studio/board')) return json(route, grouped);
    if (/\/api\/(?:tasks|jobs)(\?|$)/.test(url)) return json(route, [ready, waiting]);
    if (url.endsWith('/workbenches') || url.includes('/workbenches?')) return json(route, { items: [] });
    if (url.includes('/api/watch-paths')) return json(route, [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH }]);
    if (url.includes('/api/v1/studio/runner/status')) return json(route, { projects: {} });
    if (url.includes('/api/environment')) return json(route, { isDev: false, devTools: {} });
    if (url.includes('/api/cli/quota')) return json(route, { at: NOW, ttlSeconds: 600, snapshots: [] });
    if (url.includes('/api/cli/usage')) return json(route, { at: NOW, sessions: [] });
    return json(route, []);
  });
  await stubMockedStudioSession(page);
  await page.goto('/?includeFixtures=true', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await page.addStyleTag({
    content: 'app-error-dialog, app-offline-banner, [data-testid="error-dialog-overlay"] { display: none !important; } *, *::before, *::after { transition: none !important; }',
  });
}

for (const width of [390, 1400]) {
  test(`a waiting run shows its reason and start time at ${width} px`, async ({ page }) => {
    mkdirSync(RESULTS_DIR, { recursive: true });
    await page.setViewportSize({ width, height: 900 });
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    // The mocked shell has no live hub, so only script errors count here, not failed connections.
    page.on('console', message => {
      if (message.type() === 'error' && /TypeError|ReferenceError|NG0/.test(message.text())) pageErrors.push(message.text());
    });
    await openBoard(page);

    const run = page.getByTestId('task-card').filter({ hasText: waiting.title });
    const lane = page.getByRole('combobox', { name: 'Board lane' });
    if (width === 390) await lane.selectOption('3-progress');
    await expect(run).toBeVisible();
    const clock = await page.evaluate(iso =>
      new Date(iso).toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' }), SINCE.toISOString());
    const reason = run.getByTestId('task-card-compact-reason');
    await expect(reason).toContainText(`Waiting for a free sign-in since ${clock}`);
    await expect(run.getByTestId('task-card-compact-note')).toHaveText('All Codex sign-ins on this host are in use.');
    await expect(run).not.toHaveAttribute('data-running', 'true');
    await expect(run).not.toContainText(/running/i);
    await expect(run).not.toHaveAttribute('data-stalled');
    expect(await run.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(RESULTS_DIR, `waiting-run-${width}-${theme}--mocked.png`) });
    }

    const held = page.getByTestId('task-card').filter({ hasText: ready.title });
    if (width === 390) await lane.selectOption('2-ready');
    await expect(held).toContainText(ALL_IN_USE);
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(RESULTS_DIR, `ready-card-${width}-${theme}--mocked.png`) });
    }

    // The card detail names the same wait.
    if (width === 390) await lane.selectOption('3-progress');
    await run.getByTestId('task-card-open').click();
    const detail = page.getByTestId('studio-task').getByTestId('task-live-status');
    await expect(detail).toHaveAttribute('data-live-tone', 'waiting');
    await expect(detail).toContainText(`Waiting for a free sign-in since ${clock}`);
    await expect(detail).toContainText('All Codex sign-ins on this host are in use.');
    for (const part of [detail.locator('.status-indicator__label'), detail.getByTestId('task-live-detail-inline')]) {
      expect(await part.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    }
    const host = page.getByTestId('studio-execution-location');
    await expect(host).toContainText('runner-berlin');
    await expect(host.locator('[data-tone]')).toHaveAttribute('data-tone', 'neutral');
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(RESULTS_DIR, `detail-${width}-${theme}--mocked.png`) });
    }

    // The opened Ready card names the sign-in wait too.
    await page.getByRole('button', { name: 'Taskboard' }).first().click();
    if (width === 390) await lane.selectOption('2-ready');
    await held.getByTestId('task-card-open').click();
    const hold = page.getByTestId('studio-task').getByTestId('pickup-hold').first();
    await expect(hold.getByTestId('pickup-hold-headline')).toContainText('Waiting for a free Codex sign-in');
    await expect(hold.getByTestId('pickup-hold-reason')).toContainText(ALL_IN_USE);
    expect(await hold.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(RESULTS_DIR, `ready-detail-${width}-${theme}--mocked.png`) });
    }
    expect(pageErrors).toEqual([]);
  });
}

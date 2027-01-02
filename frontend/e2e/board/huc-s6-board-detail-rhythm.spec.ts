import { test, expect, type Page } from '@playwright/test';
import { connectStudio, edges, expectKeyboardRing, tapEdge, targetBox } from '../helpers/touch-target';
import { setTheme } from '../helpers/theme';
import * as path from 'path';
import { SNAPSHOT } from '../../src/mockups/usage-chips/app/usage-chips.fixtures';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { openPane, openPipeline } from '../helpers/task-panes';
import { chooseFullStudio } from '../helpers/mobile-phone';

/**
 * HUC-S6 (AGT-2965): board and task protocol rhythm.
 *
 * Board: tasks align to lane headings without a lane frame, lane totals equal
 * the visible task children, and every count (lane, review sub-group) shares
 * one count treatment. Task detail: the protocol keeps its chronology,
 * actions and archived run selection; on phone the contextual facts stack
 * below the controls instead of covering them.
 *
 * Fully mocked - no backend. Before captures apply the prior scoped chrome
 * over the same fixture; after captures show the shipped styles.
 */

const PROJECT = 'demo-app';
const WP = 'C:/fixtures/demo-app';
const DETAIL_ID = 'DEMO-104';
const RESULTS_DIR = process.env.JOB_RESULTS_DIR ?? '';

function makeTask(id: string, title: string, state: string, order: number) {
  return {
    id, taskKey: `${WP}::${id}`, title, state, order,
    agent: 'codex', cliType: 'codex', createdAt: '2026-09-25T09:00:00Z',
    watchPath: WP, projectName: PROJECT,
    folderPath: `${WP}/.orchestrator/tasks/${state}/${id}`,
    lastActivity: '2026-09-25T11:00:00Z', sessionName: null, model: 'gpt-5.5',
    useOwnSession: null, lastUsage: null, execution: null, commit: null,
    commits: [], ownerClientId: 'local-default', tags: [],
  };
}

const READY = [
  makeTask('DEMO-109', 'Project setup guide', '2-ready', 1),
  makeTask('DEMO-111', 'Keyboard navigation', '2-ready', 2),
];
const PROGRESS = [makeTask(DETAIL_ID, 'Session recovery', '3-progress', 1)];
const REVIEW = [
  makeTask('DEMO-098', 'Workspace health', '5-human-review', 1),
  makeTask('DEMO-097', 'Usage ledger alignment', '5-human-review', 2),
  makeTask('DEMO-096', 'Archive filter copy', '5-human-review', 3),
];
const COMPLETED = [makeTask('DEMO-090', 'Header tokens', '6-completed', 1)];
const ALL = [...READY, ...PROGRESS, ...REVIEW, ...COMPLETED];

const GROUPED = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: READY,
  progress: PROGRESS, failedPickup: [], codeNotComplete: [], review: [],
  autoReview: [], humanReview: REVIEW, completed: COMPLETED, archive: [],
};

function detailFor(task: ReturnType<typeof makeTask>) {
  return {
    info: task,
    promptMarkdown: '# Session recovery\n\nRestore a paused session with its latest checkpoint and preserve the task run history.',
    promptHistory: [], titleHistory: [],
    statusMarkdown: '## Problem\n\nSession recovery was interrupted.\n\n## Solution\n\nRestored the checkpoint and verified the run history.\n\n## Details\n\nThe archived run remains selectable.',
    contextUsage: null,
    log: [
      { timestamp: '2026-09-25T16:52:00Z', event: 'Run started' },
      { timestamp: '2026-09-25T16:55:00Z', event: 'Changes prepared' },
      { timestamp: '2026-09-25T16:58:00Z', event: 'Verification' },
    ],
    summaryState: { status: 'none', startedAt: null, finishedAt: null, errorMessage: null },
    reviewEvidence: [],
  };
}

function execStep(stepId: string, kind: string, status: string) {
  return {
    stepId, kind, status, durationMs: status === 'passed' ? 42_000 : 0,
    inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheCreationTokens: 0,
    startedAt: status === 'pending' ? null : '2026-09-25T16:52:00Z',
    completedAt: status === 'passed' ? '2026-09-25T16:52:42Z' : null,
  };
}

function pipeline() {
  const step = (id: string, displayName: string, kind: string) => ({
    id, displayName, kind, runMode: 'sequential', dependsOn: [], idempotent: true, stub: false,
  });
  const core = [step('core-agent-run', 'Agent run', 'core')];
  const post = [step('aspect-code-quality', 'Code quality', 'aspect')];
  return {
    pipeline: { id: 'standard', displayName: 'Standard task pipeline', version: 1, pre: [], core, post, allSteps: [...core, ...post] },
    execution: {
      pipelineId: 'standard', pipelineVersion: 1, jobId: DETAIL_ID, project: PROJECT,
      startedAt: '2026-09-25T16:52:00Z', completedAt: null, attempt: 2,
      previousAttempts: [{
        pipelineId: 'standard', pipelineVersion: 1, jobId: DETAIL_ID, project: PROJECT,
        startedAt: '2026-09-25T14:00:00Z', completedAt: '2026-09-25T14:05:00Z', attempt: 1,
        previousAttempts: [],
        steps: [execStep('core-agent-run', 'core', 'passed'), execStep('aspect-code-quality', 'aspect', 'passed')],
      }],
      steps: [execStep('core-agent-run', 'core', 'running'), execStep('aspect-code-quality', 'aspect', 'pending')],
    },
    cost: { steps: [], totalTokens: 0, totalCostUsd: 0, anyModelUnknown: false },
    config: {},
  };
}

const json = (body: unknown) => ({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });

async function installRoutes(page: Page): Promise<void> {
  // Phone width: the sidebar is a closed drawer, so the board and detail own
  // the viewport without any setup.
  await page.route('**/api/**', (route) => route.fulfill(json([])).catch(() => undefined));
  await stubMockedStudioSession(page);
  await page.route('**/api/workspaces/*/quota/admission**', route => route.fulfill(json({
    workspace: { status: 'ok', codingAllowed: true, hostingAllowed: true }, projects: [],
  })));
  await page.route('**/api/operator/coding-capacity**', route => route.fulfill(json({ projects: [] })));
  await page.route('**/api/deploy/run-hosts**', route => route.fulfill(json([])));
  await page.route('**/api/**/milestones**', route => route.fulfill(json({
    milestones: [], days: [], summary: { openCourseCorrections: [], teamMemberDecisions: 0, ownerDecisions: 0, codeChangeByArea: [] },
  })));
  await page.route('**/api/tasks/*/core**', route => {
    const { info, statusMarkdown, promptMarkdown } = detailFor(PROGRESS[0]);
    return route.fulfill(json({
      ...info, state: 'ready', lane: info.state, key: info.id, projectId: PROJECT, coreVersion: '1',
      pins: { cliType: info.cliType, model: info.model }, actions: { canMove: true },
      blocking: { dependencies: [] }, runtime: { location: 'none' }, runtimeVersion: '1',
      statusSummary: { state: 'ready', text: statusMarkdown, originalBytes: statusMarkdown.length, hash: 'status' },
      prompt: { state: 'ready', text: promptMarkdown, originalBytes: promptMarkdown.length, hash: 'prompt' },
      timeline: { state: 'ready', events: [] },
    }));
  });
  await page.route('**/api/tasks/*/details/**', route => {
    const url = new URL(route.request().url());
    const resource = url.pathname.split('/').at(-1);
    const { info, statusMarkdown, promptMarkdown } = detailFor(PROGRESS[0]);
    const name = url.searchParams.get('name');
    const data = resource === 'documents' ? { name, markdown: name === 'prompt' ? promptMarkdown : statusMarkdown } : {};
    return route.fulfill(json({ id: info.id, taskKey: info.taskKey, coreVersion: '1', projectId: PROJECT, attemptId: null,
      resource, version: '1', computedAt: null, state: 'ready', data, reason: null }));
  });

  await page.route('**/healthz', route => route.fulfill({ body: 'Healthy' }));
  await page.route('**/api/v1/management/credential-inventory', route =>
    route.fulfill(json({ generatedAt: '2026-09-25T09:00:00Z', items: [] })));
  await page.route('**/api/v1/studio/auth/status', (route) =>
    route.fulfill(json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null })));
  await page.route('**/api/v1/studio/board**', (route) => route.fulfill(json(GROUPED)));
  await page.route(/\/api\/v1\/projects(\?|$)/, (route) => route.fulfill(json([{
    id: PROJECT, displayName: PROJECT, shortCode: 'DEMO', workspaceId: 'ws-demo',
    storageLocation: WP, sortOrder: 0, archived: false, createdAt: '2026-09-25T09:00:00Z',
  }])));
  await page.route('**/api/v1/workspaces**', (route) => route.fulfill(json([{
    id: 'ws-demo', displayName: 'Demo Workspace', sortOrder: 0, isDefault: true,
    createdAt: '2026-09-25T09:00:00Z', projects: [{
      id: PROJECT, displayName: PROJECT, shortCode: 'DEMO', workspaceId: 'ws-demo',
      storageLocation: WP, sortOrder: 0, archived: false, createdAt: '2026-09-25T09:00:00Z',
    }],
  }])));
  await page.route(/\/api\/v1\/projects\/[^/?]+\/tasks\/[^/?]+(\?|$)/, (route) => {
    const id = decodeURIComponent(new URL(route.request().url()).pathname.split('/').pop() ?? '');
    const task = ALL.find(t => t.id === id);
    return route.fulfill(task ? json(detailFor(task)) : { status: 404, contentType: 'application/json', body: '{}' });
  });
  await page.route('**/api/tasks/grouped**', (route) => route.fulfill(json(GROUPED)));
  await page.route(/\/api\/tasks\/[^/?]+\/(output|session-events|runs)(\?|$)/, (route) => {
    const url = route.request().url();
    if (url.includes('/session-events')) return route.fulfill(json({ events: [], sessionChain: [] }));
    if (url.includes('/runs')) return route.fulfill(json({ runs: [] }));
    return route.fulfill(json([]));
  });
  await page.route(/\/api\/tasks\/[^/?]+\/pipeline(\?|$)/, (route) => route.fulfill(json(pipeline())));
  await page.route(/\/api\/tasks\/(?!grouped)[^/?]+(\?|$)/, (route) => {
    const id = decodeURIComponent(new URL(route.request().url()).pathname.split('/').pop() ?? '');
    const task = ALL.find(t => t.id === id);
    return route.fulfill(task ? json(detailFor(task)) : { status: 404, contentType: 'application/json', body: '{}' });
  });
  await page.route('**/api/tasks/acceptance-readiness', route =>
    route.fulfill(json({ checkedAtUtc: '2026-09-25T09:00:00Z', items: [] })));
  await page.route('**/api/tasks/archive?**', route => route.fulfill(json({ items: [], total: 0 })));
  await page.route('**/api/watch-paths**', (route) =>
    route.fulfill(json([{ name: PROJECT, path: WP, rootPath: WP, repositoryPath: WP }])));
  await page.route(/\/api\/(?:v1\/studio\/)?runner\/status(\?|$)/, (route) => route.fulfill(json({
    projects: { [PROJECT]: { projectName: PROJECT, mode: 'manual', activeJobId: null, activeExecution: null, queuedJobIds: [] } },
  })));
  await page.route(/\/api\/projects\/[^/]+\/workbenches/, (route) => route.fulfill(json({ items: [] })));
  await page.route(/\/api\/git\/hygiene(\?|$)/, (route) => route.fulfill(json({})));
  await page.route('**/api/environment**', (route) =>
    route.fulfill(json({ isDev: false, devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false } })));
  await page.route('**/api/cli/usage**', (route) => route.fulfill(json({ at: '2026-09-25T07:00:00Z', sessions: [] })));
  await page.route('**/api/cli/quota**', (route) =>
    route.fulfill(json({ at: '2026-09-25T07:00:00Z', ttlSeconds: 600, snapshots: [] })));
  // The shell now reads a workspace cockpit projection. Keep its real header
  // component on the same pinned data as the HUC integration matrix.
  await page.route('**/api/usage/cockpit**', (route) => {
    const workspaceId = new URL(route.request().url()).searchParams.get('workspaceId') || SNAPSHOT.workspaceId;
    return route.fulfill(json({ ...SNAPSHOT, workspaceId }));
  });
}

async function cleanOverlays(page: Page): Promise<void> {
  await page.evaluate(() => {
    document.querySelectorAll('vite-error-overlay, app-error-dialog, [data-testid="error-dialog-overlay"]')
      .forEach((n) => n.remove());
  });
}

async function capture(page: Page, surface: string, width: number): Promise<void> {
  if (!RESULTS_DIR) return;
  // The fixture has no SignalR backend; hide its unrelated offline overlay.
  await page.addStyleTag({ content: 'app-offline-banner { display: none !important; }' });
  const before = await page.addStyleTag({ content: surface === 'board' ? `
    .column { background: var(--column-bg, #181825) !important; border-radius: 12px !important; padding: var(--studio-spacing-4) !important; }
    .column__subsection { padding: var(--studio-spacing-3) !important; border: 1px solid var(--studio-border) !important; border-radius: 10px !important; }
  ` : `
    .result__overview { padding: 10px 12px !important; border: 1px solid var(--studio-border) !important; border-radius: 6px !important; background: var(--studio-bg-elevated) !important; }
    @media (max-width: 720px) { .detail__panes { flex-direction: row !important; overflow-y: hidden !important; } .detail__panes .pane { flex: var(--pane-weight) !important; min-height: 0 !important; } .detail__panes .pane__splitter { display: block !important; } }
  ` });
  for (const theme of ['light', 'dark'] as const) {
    await page.evaluate((value) => { document.documentElement.dataset['studioTheme'] = value; }, theme);
    await cleanOverlays(page);
    await page.screenshot({ path: path.join(RESULTS_DIR, `${surface}-before-${width}-${theme}--mocked.png`), animations: 'disabled' });
  }
  await before.evaluate((element) => element.remove());
  for (const theme of ['light', 'dark'] as const) {
    await page.evaluate((value) => { document.documentElement.dataset['studioTheme'] = value; }, theme);
    await page.screenshot({ path: path.join(RESULTS_DIR, `${surface}-after-${width}-${theme}--mocked.png`), animations: 'disabled' });
  }
}

const WIDTHS = [390, 1024, 1728] as const;

test.describe('HUC-S6 board and task protocol rhythm', () => {
  test('protocol events keep their order and one timestamp column', async ({ page }) => {
    await page.setViewportSize({ width: 1024, height: 780 });
    await installRoutes(page);
    await page.goto(`/?job=${encodeURIComponent(DETAIL_ID)}&watchPath=${encodeURIComponent(WP)}`,
      { waitUntil: 'domcontentloaded', timeout: 60_000 });
    await openPane(page, 'runs');
    await page.getByTestId('protocol-maximize-log').click();
    const rows = page.getByTestId('protocol-log-row');
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(0)).toContainText('Run started');
    await expect(rows.nth(1)).toContainText('Changes prepared');
    await expect(rows.nth(2)).toContainText('Verification');
    const times = await rows.locator('[data-testid="protocol-log-time"]').all();
    const x = await Promise.all(times.map(async (time) => (await time.boundingBox())?.x ?? -1));
    expect(new Set(x).size).toBe(1);
  });

  for (const width of WIDTHS) {
    test(`board lanes at ${width}px: totals equal visible children, one count treatment`, async ({ page }) => {
      await page.setViewportSize({ width, height: 780 });
      await page.addInitScript((project) => {
        localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
          v: 1, tabs: [{ kind: 'board', projectName: project }], activeKey: `board:${project}`,
        }));
      }, PROJECT);
      await installRoutes(page);
      await page.goto('/?includeFixtures=true', { waitUntil: 'domcontentloaded', timeout: 60_000 });
      const review = page.locator('[data-testid="lane-5-human-review"]').first();
      if (width === 390) await page.getByTestId('mobile-lane-picker').locator('select').selectOption('5-human-review');
      await expect(review).toBeVisible({ timeout: 15_000 });

      for (const state of ['2-ready', '3-progress', '5-human-review']) {
        const lane = page.locator(`[data-testid="lane-${state}"]`).first();
        if (!(await lane.isVisible())) continue;
        const count = Number((await lane.getByTestId(`lane-count-${state}`).locator('span').first().textContent())?.trim());
        await expect(lane.locator('app-job-card')).toHaveCount(count);
      }
      if (width === 390) {
        const picker = page.getByTestId('mobile-lane-picker').locator('select');
        const visibleLanes = page.locator('.column[data-testid^="lane-"]:visible').filter({ has: page.locator('app-job-card') });
        await expect(visibleLanes).toHaveCount(1);
        const mutations: string[] = [];
        page.on('request', (request) => {
          if (['POST', 'PUT', 'PATCH', 'DELETE'].includes(request.method()) && /\/api\/tasks\//.test(request.url())) mutations.push(request.url());
        });
        await picker.selectOption('3-progress');
        await expect(page.getByTestId('lane-3-progress').first()).toBeVisible();
        await expect(review).toBeHidden();
        await cleanOverlays(page);
        for (const theme of ['light', 'dark'] as const) {
          await page.evaluate(value => { localStorage.setItem('atp.studio.theme', value); document.documentElement.dataset['studioTheme'] = value; }, theme);
          if (RESULTS_DIR) await page.screenshot({ path: path.join(RESULTS_DIR, `board-390-${theme}.png`), animations: 'disabled' });
        }
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
        await picker.selectOption('5-human-review');
        await expect(review).toBeVisible();
        await expect(page.getByTestId('lane-3-progress').first()).toBeHidden();
        expect(mutations).toEqual([]);
      }

      if (width >= 1024) {
        // Lane frame is flat: task rows align with the lane heading's inline start.
        const head = await review.locator('.column__header').boundingBox();
        const card = await review.locator('app-job-card').first().boundingBox();
        expect(Math.abs((head?.x ?? 0) - (card?.x ?? 0))).toBeLessThanOrEqual(1);
        // Every count shares one treatment: lane total and sub-group count match.
        const styleOf = (sel: string) => review.locator(sel).first().evaluate((el) => {
          const s = getComputedStyle(el);
          return [s.backgroundColor, s.borderRadius, s.fontSize, s.fontVariantNumeric, s.height].join('|');
        });
        const sub = review.locator('.column__subsection-count');
        if (await sub.count()) expect(await styleOf('.column__subsection-count')).toBe(await styleOf('.column__count'));
        // No status accent bar on lane frames.
        const borderLeft = await review.evaluate((el) => getComputedStyle(el).borderLeftWidth);
        expect(borderLeft).toBe('0px');
      }
      await capture(page, 'board', width);
    });

    test(`task detail at ${width}px: protocol chronology, actions and archived run selection`, async ({ page }) => {
      await page.setViewportSize({ width, height: 780 });
      await page.addInitScript(() => {
        localStorage.setItem('taskboard.panesVisible', JSON.stringify({ prompt: true, protocol: true, git: false }));
      });
      await installRoutes(page);
      await page.goto(`/?job=${encodeURIComponent(DETAIL_ID)}&watchPath=${encodeURIComponent(WP)}`,
        { waitUntil: 'domcontentloaded', timeout: 60_000 });
      await cleanOverlays(page);
      await openPipeline(page);
      const overview = page.getByTestId('overview-pipeline');
      await expect(overview).toBeVisible({ timeout: 15_000 });

      // Archived run selection remains: current #2 plus the archived #1.
      const switcher = page.getByTestId('overview-pipeline-run-switcher');
      await expect(switcher).toBeVisible();
      await openPipeline(page);
      await expect(switcher.locator('[data-testid="overview-pipeline-run-option"]')).toHaveCount(2);
      const archived = switcher.locator('[data-testid="overview-pipeline-run-option"][data-attempt="1"]');
      await archived.click();
      await expect(archived).toHaveAttribute('aria-selected', 'true');
      const current = switcher.locator('[data-testid="overview-pipeline-run-option"][data-attempt="2"]');
      await current.click();
      await expect(current).toHaveAttribute('aria-selected', 'true');
      await openPane(page, 'result');
      const result = page.getByTestId('result-view');
      await expect(result).toBeVisible();
      await expect(result.getByTestId('protocol-copy-markdown')).toHaveCount(1);
      await expect(result.getByTestId('protocol-more-actions')).toHaveCount(1);
      const overviewFrame = await result.getByTestId('result-overview').evaluate((element) => {
        const style = getComputedStyle(element);
        return { left: style.borderLeftWidth, top: style.borderTopWidth };
      });
      expect(overviewFrame).toEqual({ left: '0px', top: '1px' });

      // Task controls stay reachable and are not covered by the facts region.
      const panes = page.getByTestId('detail-panes');
      await expect(panes).toBeVisible();
      const sections = panes.locator('section.pane');
      expect(await sections.count()).toBeGreaterThan(0);
      for (const pane of await sections.all()) {
        const box = await pane.boundingBox();
        expect(box?.width ?? 0).toBeGreaterThan(0);
        expect((box?.x ?? 0) + (box?.width ?? 0)).toBeLessThanOrEqual(width + 1);
      }
      await openPipeline(page);
      const facts = page.getByTestId('overview-pipeline');
      const factsBox = await facts.boundingBox();
      expect(factsBox).not.toBeNull();
      for (const control of await page.locator('[data-testid="studio-task-pager-position"], [data-testid="task-pane-tab-brief"]').all()) {
        if (!(await control.isVisible())) continue;
        const box = await control.boundingBox();
        expect(box).not.toBeNull();
        const intersects = !!box && !!factsBox && box.x < factsBox.x + factsBox.width && box.x + box.width > factsBox.x
          && box.y < factsBox.y + factsBox.height && box.y + box.height > factsBox.y;
        expect(intersects).toBe(false);
      }
      await capture(page, 'detail', width);
    });
  }
});

test.describe('Phone touch targets', () => {
  test.describe.configure({ timeout: 180_000 });
  test.use({ viewport: { width: 390, height: 844 }, navigationTimeout: 60_000, actionTimeout: 30_000, hasTouch: true, serviceWorkers: 'block' });
  test.beforeEach(({ page }) => chooseFullStudio(page));

  test('lane help and collapse respond independently at all four edges', async ({ page }, testInfo) => {
    await connectStudio(page);
    await installRoutes(page);
    await page.route('**/api/concept-docs/lane-2-ready', route =>
      route.fulfill({ json: { title: 'Ready', body: 'Choose the next ready card.' } }));
    await page.goto('/?includeFixtures=true', { waitUntil: 'domcontentloaded' });
    const picker = page.getByRole('combobox', { name: 'Board lane' });
    await expect(picker).toBeVisible({ timeout: 45_000 });
    const lane = page.getByTestId('lane-2-ready');
    const help = lane.getByTestId('info-button-lane-2-ready');
    const collapse = lane.getByTestId('lane-collapse-2-ready');
    const modal = page.getByTestId('info-button-modal-lane-2-ready');
    const rail = page.getByTestId('lane-rail-2-ready');

    await expect(lane.getByTestId('task-card').first()).toBeVisible({ timeout: 45_000 });

    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: path.join(RESULTS_DIR || testInfo.outputDir, `lane-controls-390-${theme}.png`) });
      const info = await targetBox(help, 24, 24);
      const toggle = await targetBox(collapse, 44, 44);
      expect(info.x + info.width).toBeLessThanOrEqual(toggle.x);
      await targetBox(picker, 44, 44);
      const card = await lane.getByTestId('task-card').first().boundingBox();
      expect(card!.width).toBeGreaterThanOrEqual((await lane.boundingBox())!.width - 2);
      await expectKeyboardRing(collapse);
      await expectKeyboardRing(help);
      for (const edge of edges) {
        await tapEdge(help, edge);
        await expect(modal).toContainText('Choose the next ready card.');
        await page.keyboard.press('Escape');
        await expect(modal).toBeHidden();
        await tapEdge(collapse, edge);
        await expect(rail).toBeVisible();
        await rail.tap();
        await expect(help).toBeVisible();
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
    await expect(picker).toBeHidden();
    expect((await collapse.boundingBox())!.height).toBeLessThanOrEqual(22);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: path.join(RESULTS_DIR || testInfo.outputDir, `lane-controls-1440-${theme}.png`) });
    }
  });

  test('the detail pane tabs switch at all four edges', async ({ page }, testInfo) => {
    await connectStudio(page);
    await installRoutes(page);
    await page.goto(`/?job=${encodeURIComponent(DETAIL_ID)}&watchPath=${encodeURIComponent(WP)}`, { waitUntil: 'domcontentloaded' });
    // The full tab row scrolls horizontally at 390 px.
    const panes = [['team', 'prompt'], ['brief', 'prompt']] as const;
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const brief = page.getByTestId('task-pane-tab-brief');
      await expect(brief).toBeVisible({ timeout: 45_000 });
      await brief.scrollIntoViewIfNeeded();
      await page.screenshot({ path: path.join(RESULTS_DIR || testInfo.outputDir, `pane-controls-390-${theme}.png`) });
      await expectKeyboardRing(brief);
      for (const edge of edges) {
        for (const [option, pane] of panes) {
          const button = page.getByTestId('task-pane-tab-' + option);
          await button.scrollIntoViewIfNeeded();
          await targetBox(button, 44, 44);
          await tapEdge(button, edge);
          await expect(button).toHaveAttribute('aria-selected', 'true');
          await expect(page.getByTestId('pane-' + pane)).toBeVisible();
          await expect(page.getByTestId('detail-panes')).toHaveAttribute('data-pane', option);
        }
      }
    }
    await page.setViewportSize({ width: 1024, height: 844 });
    await expect(page.getByTestId('task-pane-tab-brief')).toBeVisible();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: path.join(RESULTS_DIR || testInfo.outputDir, `pane-controls-1024-${theme}.png`) });
    }
  });
});

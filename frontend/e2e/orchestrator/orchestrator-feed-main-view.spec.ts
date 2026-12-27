import { expect, test, type Page, type TestInfo } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { dismissDevErrorDialog, setTheme, type Theme } from '../helpers/theme';

const PROJECTS = ['Agent Studio', 'Runbook', 'Taskboard'];
const FEED = '/api/runner/orchestrator-feed';
const WATCH_PATH = '/tmp/agent-studio';
const EMPTY_GROUPED = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
  failedPickup: [], codeNotComplete: [], review: [], autoReview: [],
  humanReview: [], escalated: [], completed: [], archive: [],
};

interface FeedEntry {
  ts: string;
  kind: 'alert' | 'decision' | 'action' | 'observation' | 'intervention';
  topic: string;
  summary: string;
  reasoning: string | null;
  project: string;
  watchPath: string;
  jobId: string;
  tokenUsage: {
    model: string;
    thinkingLevel: string;
    inputTokens: number;
    outputTokens: number;
    cacheReadTokens: number;
    cacheCreationTokens: number;
  };
}

function buildEntries(): FeedEntry[] {
  const now = Date.now();
  const recurringKinds: FeedEntry['kind'][] = ['decision', 'action', 'observation', 'intervention'];
  return Array.from({ length: 500 }, (_, index) => {
    const kind = index < 3 ? 'alert' : recurringKinds[index % recurringKinds.length];
    return {
      ts: new Date(now - index * 60_000).toISOString(),
      kind,
      topic: index < 3 ? 'pipeline-health' : kind === 'decision' ? 'route/decision' : `watcher/${kind}`,
      summary: index < 3
        ? `Fresh alert ${index + 1} needs operator attention`
        : `Workspace event ${String(index + 1).padStart(3, '0')} completed without intervention`,
      reasoning: kind === 'decision' ? 'Recorded evidence cleared the configured correctness floor.' : null,
      project: PROJECTS[index % PROJECTS.length],
      watchPath: WATCH_PATH,
      jobId: `AGT-${2440 + index}`,
      tokenUsage: {
        model: 'gpt-5.6-terra',
        thinkingLevel: 'medium',
        inputTokens: 1200 + index,
        outputTokens: 240,
        cacheReadTokens: 4000,
        cacheCreationTokens: 0,
      },
    };
  });
}

const REGISTRY_PROJECTS = PROJECTS.map((displayName, index) => ({
  sourceType: 'local-folder',
  id: `project-${index + 1}`,
  displayName,
  shortCode: ['AGT', 'RUN', 'TSK'][index],
  workspaceId: 'workspace-1',
  color: null,
  cliDefault: null,
  modelDefault: null,
  sortOrder: index,
  storageLocation: `${WATCH_PATH}/${index}`,
  repositoryPath: null,
  rootPath: `${WATCH_PATH}/${index}`,
  repositoryUrl: null,
  urls: [],
  archived: false,
  createdAt: '2026-07-30T07:00:00Z',
}));

function evidenceDir(testInfo: TestInfo): string {
  const root = process.env['JOB_RESULTS_DIR']?.trim()
    ? resolve(process.env['JOB_RESULTS_DIR'])
    : testInfo.outputDir;
  const dir = join(root, 'feed-main-view');
  mkdirSync(dir, { recursive: true });
  return dir;
}

async function mockStudio(page: Page, currentEntries: () => readonly FeedEntry[], ownerEntries: readonly object[] = []): Promise<void> {
  await page.route('**/healthz', route => route.fulfill({ json: { status: 'ok' } }));
  await page.route('**/update/status', route => route.fulfill({
    json: { phase: 'idle', isRunning: false, behindBy: 0 },
  }));
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({
    json: {
      connectionId: 'orchestrator-feed-e2e',
      connectionToken: 'orchestrator-feed-e2e',
      negotiateVersion: 1,
      availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
    },
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (message.toString().includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/**', route => {
    const url = new URL(route.request().url());
    const json = (body: unknown) => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify(body),
    });

    if (url.pathname === '/api/v1/studio/auth/status') {
      return json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
    }
    if (url.pathname === '/api/runner/orchestrator-feed') return json({ entries: currentEntries(), ownerEntries });
    if (url.pathname === '/api/usage/cockpit') return json({ workspaceId: 'workspace-1', clis: [], cost: null });
    if (url.pathname === '/api/runner/global/orchestrator-session') {
      return json({
        project: '(global)',
        session: {
          sessionId: 'feed-main-session',
          model: 'gpt-5.6-terra',
          bootedAt: '2026-07-30T07:30:00Z',
          bootPromptPreview: 'Monitor every watched project.',
          bootReplyPreview: 'Monitoring all projects. Three fresh alerts need a closer look.',
          cumulativeInputTokens: 120000,
          cumulativeOutputTokens: 18000,
          cumulativeCacheReadTokens: 420000,
          cumulativeCacheCreationTokens: 12000,
          calls: 24,
          lastUsedAt: '2026-07-30T08:00:00Z',
          lastError: null,
        },
      });
    }
    if (url.pathname === '/api/watch-paths') {
      return json(PROJECTS.map(name => ({ name, path: WATCH_PATH, rootPath: WATCH_PATH })));
    }
    if (url.pathname === '/api/v1/studio/board') return json(EMPTY_GROUPED);
    if (url.pathname === '/api/tasks/archive') return json({ items: [], total: 0 });
    if (url.pathname === '/api/tasks') return json([]);
    if (url.pathname === '/api/v1/studio/runner/status') return json({ projects: {} });
    if (url.pathname === '/api/runner/pickup-gates') return json({ projects: {} });
    if (url.pathname === '/api/v1/workspaces') {
      return json([{
        id: 'workspace-1', displayName: 'Workspace', sortOrder: 0, isDefault: true,
        color: null, createdAt: '2026-07-30T07:00:00Z', projects: REGISTRY_PROJECTS,
      }]);
    }
    if (url.pathname === '/api/v1/projects') return json(REGISTRY_PROJECTS);
    if (/^\/api\/workspaces\/[^/]+\/quota\/admission$/.test(url.pathname)) {
      return json({ workspaceId: 'workspace-1', workspace: {
        projectId: null, project: null, status: 'ok', message: null, overrideActive: false,
        codingAllowed: true, hostingAllowed: true, limited: false,
      }, projects: [] });
    }
    if (/^\/api\/bus\/[^/]+\/messages$/.test(url.pathname)) return json([]);
    if (
      url.pathname === '/api/tags'
      || url.pathname === '/api/clients'
      || url.pathname === '/api/clients/'
    ) return json([]);
    if (url.pathname === '/api/v1/studio/orchestrator/sessions') return json({ sessions: [] });
    if (url.pathname === '/api/cli/quota') return json({ snapshots: [], ttlSeconds: 600 });
    if (/\/api\/cli\/[^/]+\/models$/.test(url.pathname)) return json({ models: [], source: 'feed-e2e' });
    if (url.pathname === '/api/runner/token-summary-aggregate') {
      return json({
        projects: PROJECTS.length,
        orchestratorEntries: currentEntries().length,
        orchestratorLlmCalls: currentEntries().length,
        totalInputTokens: 600000,
        totalOutputTokens: 120000,
        totalCacheReadTokens: 2000000,
        totalCacheCreationTokens: 0,
        estimatedApiCostUsd: 4.2,
        allModelsPriced: true,
        byModel: [],
        byProject: [],
        fetchedAt: '2026-07-30T08:00:00Z',
        disclaimer: 'Captured test data.',
      });
    }
    if (url.pathname === '/api/workspace/tokens/timeline') {
      return json({
        windowStart: '2026-07-29T08:00:00Z',
        windowEnd: '2026-07-30T08:00:00Z',
        windowHours: 24,
        bucketMinutes: 60,
        bucketCount: 24,
        cells: [],
        projects: [],
        fetchedAt: '2026-07-30T08:00:00Z',
        disclaimer: 'Captured test data.',
      });
    }
    if (url.pathname === '/api/workspace/tokens/expensive-jobs') return json({ jobs: [] });
    if (url.pathname === '/api/adhoc-usage') {
      return json({
        calls: 0,
        inputTokens: 0,
        outputTokens: 0,
        cacheReadTokens: 0,
        cacheCreationTokens: 0,
        estimatedApiCostUsd: 0,
        allModelsPriced: true,
        bySource: [],
        byDay: [],
        byModel: [],
        logPath: '',
        logSizeBytes: 0,
        logModifiedAt: null,
        disclaimer: '',
      });
    }
    if (url.pathname.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    if (url.pathname.endsWith('/design-walks')) return json({ walks: [] });
    if (url.pathname === '/api/deploy/run-hosts') return json([]);
    if (url.pathname === '/api/crash-recovery/pending') return json({ pending: [] });
    if (url.pathname === '/api/v1/management/remote-hosts') return json([]);
    if (url.pathname === '/api/v1/management/links') return json([]);
    if (url.pathname === '/api/v1/management/credential-inventory') return json({ generatedAt: new Date().toISOString(), items: [] });
    return json({});
  });
}

test('Owner actions show accepted, refused and decided records by day in light, dark and narrow layouts', async ({ page }, testInfo) => {
  test.setTimeout(90_000);
  const today = new Date();
  today.setHours(12, 0, 0, 0);
  const yesterday = new Date(today);
  yesterday.setDate(yesterday.getDate() - 1);
  const dayValue = `${today.getFullYear()}-${String(today.getMonth() + 1).padStart(2, '0')}-${String(today.getDate()).padStart(2, '0')}`;
  const ownerEntries = [
    { ts: today.toISOString(), kind: 'owner_action', topic: 'lane-move', summary: 'DEMO-14: accepted', project: 'Agent Studio', watchPath: WATCH_PATH, jobId: 'DEMO-14' },
    { ts: new Date(today.getTime() - 60_000).toISOString(), kind: 'owner_action', topic: 'refusal', summary: 'DEMO-6: acceptance refused', reasoning: 'Missing integration evidence', project: 'Agent Studio', watchPath: WATCH_PATH, jobId: 'DEMO-6' },
    { ts: new Date(today.getTime() - 120_000).toISOString(), kind: 'owner_action', topic: 'dossier-decision', summary: 'Decided DEMO-W2: feature-spawn', project: 'Agent Studio', dossierId: 'demo-w2' },
    { ts: yesterday.toISOString(), kind: 'owner_action', topic: 'lane-move', summary: 'DEMO-9: reissued', project: 'Agent Studio', watchPath: WATCH_PATH, jobId: 'DEMO-9' },
  ];
  await mockStudio(page, () => [], ownerEntries);
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/feed', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await page.getByTestId('feed-kind-owner_action').click();
  await expect(page.getByTestId('orchestrator-feed-entry')).toHaveCount(4);
  await page.getByTestId('activity-day-filter').fill(dayValue);
  await expect(page.getByTestId('orchestrator-feed-entry')).toHaveCount(3);
  await expect(page.getByTestId('feed-kind-owner_action')).toContainText('3');
  await page.getByTestId('orchestrator-feed-entry').filter({ hasText: 'acceptance refused' }).click();
  await expect(page.getByTestId('orchestrator-feed-detail')).toContainText('Missing integration evidence');
  await expect(page.getByTestId('orchestrator-entry-task')).toHaveCount(2);
  await expect(page.getByTestId('orchestrator-entry-dossier')).toHaveAttribute('href', '#/projects/project-1/workbenches/demo-w2');
  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(evidenceDir(testInfo), `owner-actions-${theme}.png`) });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(page.getByTestId('activity-day-filter')).toBeVisible();
  await expect(page.getByTestId('orchestrator-feed-entry')).toHaveCount(3);
  await expect(page.getByTestId('orchestrator-feed-entry').first()).toBeInViewport();
  await page.screenshot({ path: join(evidenceDir(testInfo), 'owner-actions-390px.png'), fullPage: true });
});

test('Created and reissued owner rows show project codes and display keys at 1280 and 390', async ({ page }, testInfo) => {
  const now = new Date().toISOString();
  const ownerEntries = [
    { ts: now, kind: 'owner_action', topic: 'card-created', summary: 'Created AGT-20: Demo card',
      project: 'Agent Studio', watchPath: '/tmp/agent-studio', jobId: 'shared-id' },
    { ts: now, kind: 'owner_action', topic: 'lane-move', summary: 'Reissued RUN-20: review requested changes',
      project: 'Runbook', watchPath: '/tmp/runbook', jobId: 'shared-id' },
  ];
  await mockStudio(page, () => [], ownerEntries);
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto('/#/feed', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await page.getByTestId('feed-kind-owner_action').click();
  const rows = page.getByTestId('orchestrator-feed-entry');
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(0).getByTestId('orchestrator-entry-project')).toHaveText('AGT');
  await expect(rows.nth(0).getByTestId('orchestrator-entry-summary')).toHaveText('Created AGT-20: Demo card');
  await expect(rows.nth(1).getByTestId('orchestrator-entry-project')).toHaveText('RUN');
  await expect(rows.nth(1).getByTestId('orchestrator-entry-summary')).toHaveText('Reissued RUN-20: review requested changes');
  await expect(page.getByTestId('orchestrator-feed')).not.toContainText('/tmp/');
  await page.screenshot({ path: join(evidenceDir(testInfo), 'owner-created-reissued-1280.png') });
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(rows).toHaveCount(2);
  await page.screenshot({ path: join(evidenceDir(testInfo), 'owner-created-reissued-390.png'), fullPage: true });
});

test('the Overview Activity view tab focuses the workspace feed', async ({ page }, testInfo) => {
  const entries = buildEntries().slice(0, 3);
  await page.addInitScript(() => {
    localStorage.setItem('atp.orchestrator-feed.alerts-seen-at', '2026-01-01T00:00:00Z');
    localStorage.removeItem('atp.studio.tabs.v1');
  });
  await mockStudio(page, () => entries);
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);

  // AGT-5019: the feed is the Activity view tab of the sidebar Overview area.
  await page.getByTestId('studio-nav-overview').click();
  const activityTab = page.getByTestId('studio-view-tab-feed');
  await expect(activityTab).toHaveAttribute('aria-selected', 'false');
  await activityTab.click();

  await expect(page).toHaveURL(/#\/feed$/);
  await expect(page.getByTestId('studio-view-title')).toContainText('Activity across projects');
  await expect(page.getByTestId('orchestrator-feed')).toHaveAttribute('data-mode', 'embedded');
  await expect(page.locator('app-project-overlays app-orchestrator-feed')).toHaveCount(0);
  await expect(activityTab).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByTestId('studio-nav-overview')).toHaveAttribute('aria-current', 'page');

  await activityTab.click();
  await expect(page).toHaveURL(/#\/feed$/);
  await expect(page.getByTestId('orchestrator-feed')).toHaveCount(1);
  await expect(page.locator('app-project-overlays app-orchestrator-feed')).toHaveCount(0);
  await page.screenshot({ path: join(evidenceDir(testInfo), 'activity-shortcut-tab.png'), fullPage: false });
});

test('Activity alert names lanes, exposes its next step, and keeps the message readable', async ({ page }, testInfo) => {
  const message = '5-human-review drain rate is 0/h with 7 queued; review acceptance and integration are waiting';
  const entry: FeedEntry = { ...buildEntries()[0], summary: message, jobId: 'AGT-3645',
    topic: 'watcher-finding-raised', reasoning: null };
  await mockStudio(page, () => [{ ...entry, stall: {
    subject: 'card:AGT-3645:5-human-review', severity: 'warning', sinceUtc: entry.ts,
    blockedCount: 1, affectedCards: ['AGT-3645'],
    suggestedAction: 'Open the card and decide acceptance or integration.', evidence: {},
  } }]);
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto('/#/feed', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  // The mocked shell can mount an empty global error dialog while unrelated
  // polling endpoints settle. Keep it out of Activity visual evidence.
  await page.addStyleTag({ content: 'app-error-dialog { display: none !important; }' });
  await setTheme(page, 'light');
  const summary = page.getByTestId('orchestrator-entry-summary');
  await expect(summary).toContainText('Human review drain rate');
  const visibleSixty = await summary.evaluate(element => {
    const text = element.firstChild;
    if (!text) return false;
    const range = document.createRange();
    range.setStart(text, 0);
    range.setEnd(text, Math.min(60, text.textContent?.length ?? 0));
    return range.getBoundingClientRect().right <= element.getBoundingClientRect().right + 1;
  });
  expect(visibleSixty).toBe(true);
  const action = page.getByTestId('orchestrator-suggested-action');
  await expect(action.getByRole('button', { name: 'Open the card and decide acceptance or integration.' })).toBeVisible();
  const output = evidenceDir(testInfo);
  await page.screenshot({ path: join(output, 'activity-1280-light--mocked.png') });
  await setTheme(page, 'dark');
  await page.screenshot({ path: join(output, 'activity-1280-dark--mocked.png') });
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(summary).toHaveCSS('white-space', 'normal');
  await summary.evaluate(element => element.scrollIntoView({ block: 'center', inline: 'nearest' }));
  const wrappedLines = await summary.evaluate(element =>
    element.getBoundingClientRect().height / parseFloat(getComputedStyle(element).lineHeight));
  expect(wrappedLines).toBeGreaterThan(1);
  await page.screenshot({ path: join(output, 'activity-390-dark--mocked.png') });
});

test('Feed main view: route, Activity icon, fresh-alert badge, windowing, live stability, and responsive themes', async ({ page }, testInfo) => {
  test.setTimeout(90_000);
  let entries = buildEntries();
  const pageErrors: string[] = [];
  const consoleErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => {
    if (message.type() !== 'error') return;
    const text = message.text();
    if (!/favicon/i.test(text)) consoleErrors.push(text);
  });
  await page.addInitScript(() => {
    localStorage.setItem('atp.orchestrator-feed.alerts-seen-at', '2026-01-01T00:00:00Z');
    localStorage.removeItem('atp.studio.tabs.v1');
    localStorage.setItem('activeProjects', '[]');
  });
  await mockStudio(page, () => entries);
  await page.setViewportSize({ width: 1440, height: 960 });
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);

  await page.getByTestId('studio-nav-overview').click();
  const activityTab = page.getByTestId('studio-view-tab-feed');
  await expect(activityTab).toBeVisible();

  await activityTab.click();
  await expect(page).toHaveURL(/#\/feed$/);
  await expect(page.getByTestId('orchestrator-feed')).toHaveAttribute('data-mode', 'embedded');
  await expect(activityTab).toHaveAttribute('aria-selected', 'true');

  const renderedEntries = page.getByTestId('orchestrator-feed-entry');
  await expect(renderedEntries).toHaveCount(100);
  await expect(page.getByTestId('feed-kind-all')).toHaveClass(/orch-feed__filter--active/);
  await expect(page.getByTestId('orchestrator-feed')).toContainText('All projects · All activity · newest first');
  await expect(page.getByTestId('orchestrator-feed-load-older')).toContainText('100 older events');
  await expect(page.getByTestId('orchestrator-entry-task').first()).toHaveAttribute('aria-label', /Open task AGT-/);

  const firstProjects = await renderedEntries.evaluateAll(rows =>
    rows.slice(0, 6).map(row => row.getAttribute('data-project')),
  );
  expect(firstProjects).toEqual(['Agent Studio', 'Runbook', 'Taskboard', 'Agent Studio', 'Runbook', 'Taskboard']);
  const firstTimes = await renderedEntries.locator('time').evaluateAll(times =>
    times.slice(0, 6).map(time => Date.parse(time.getAttribute('datetime') || '')),
  );
  expect(firstTimes).toEqual([...firstTimes].sort((a, b) => b - a));
  await expect(page.getByTestId('orchestrator-entry-project').nth(0)).toHaveText('AGT');
  await expect(page.getByTestId('orchestrator-entry-project').nth(1)).toHaveText('RUN');
  await expect(page.getByTestId('orchestrator-entry-project').nth(2)).toHaveText('TSK');
  await expect(page.getByTestId('orchestrator-feed-day').first()).not.toContainText(/Agent Studio|Runbook|Taskboard/);

  const eventKinds: FeedEntry['kind'][] = ['alert', 'decision', 'action', 'observation', 'intervention'];
  const eventBoxes = await Promise.all(eventKinds.map(kind =>
    page.locator(`[data-testid="orchestrator-feed-entry"][data-entry-kind="${kind}"]`).first().boundingBox(),
  ));
  expect(eventBoxes.every(Boolean)).toBe(true);
  const entryLeft = eventBoxes[0]!.x;
  const entryRight = eventBoxes[0]!.x + eventBoxes[0]!.width;
  for (const box of eventBoxes.slice(1)) {
    expect(Math.abs(box!.x - entryLeft)).toBeLessThanOrEqual(1);
    expect(Math.abs((box!.x + box!.width) - entryRight)).toBeLessThanOrEqual(1);
    expect(Math.abs(box!.height - eventBoxes[0]!.height)).toBeLessThanOrEqual(1);
  }
  for (const testId of [
    'orchestrator-entry-time',
    'orchestrator-entry-project',
    'orchestrator-entry-kind',
    'orchestrator-entry-summary',
    'orchestrator-entry-disclosure',
  ]) {
    const boxes = await Promise.all(eventKinds.map(kind =>
      page.locator(`[data-testid="orchestrator-feed-entry"][data-entry-kind="${kind}"]`)
        .first()
        .getByTestId(testId)
        .boundingBox(),
    ));
    expect(boxes.every(Boolean)).toBe(true);
    for (const box of boxes.slice(1)) {
      expect(Math.abs(box!.x - boxes[0]!.x), `${testId} left edge`).toBeLessThanOrEqual(1);
      expect(Math.abs(box!.width - boxes[0]!.width), `${testId} width`).toBeLessThanOrEqual(1);
    }
  }
  await expect(page.getByTestId('orchestrator-entry-context').first()).toBeHidden();

  const globalStatus = page.getByTestId('global-orchestrator-status');
  await expect(globalStatus).toContainText('Scope All projects');
  await expect(globalStatus).toContainText('Model gpt-5.6-terra');
  await expect(globalStatus).toContainText('claude -r feed-main-session');
  await expect(page.getByTestId('global-orchestrator-card')).not.toContainText('Monitoring all projects');
  expect((await globalStatus.boundingBox())?.height).toBeLessThanOrEqual(40);
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write'], { origin: new URL(page.url()).origin });
  await page.getByTestId('global-orchestrator-command').click();
  await expect(page.getByTestId('global-orchestrator-command')).toContainText('✓ Copied');
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe('claude -r feed-main-session');
  await page.getByTestId('global-orchestrator-toggle').click();
  await expect(page.getByTestId('global-orchestrator-details')).toContainText('120,000 / 18,000');
  await page.getByTestId('global-orchestrator-toggle').click();

  for (const surface of [
    page.getByTestId('global-orchestrator-card'),
    page.getByTestId('orchestrator-feed-filters'),
    page.getByTestId('orchestrator-feed-stream'),
    page.getByTestId('orchestrator-feed-detail'),
  ]) {
    const chrome = await surface.evaluate(element => {
      const style = getComputedStyle(element);
      return {
        borderRadius: style.borderRadius,
        borderTopWidth: style.borderTopWidth,
        boxShadow: style.boxShadow,
      };
    });
    expect(chrome.borderRadius).toBe('0px');
    expect(chrome.borderTopWidth).toBe('0px');
    expect(chrome.boxShadow).toBe('none');
  }

  await page.getByTestId('orchestrator-entry-project').first().click();
  await expect(renderedEntries).toHaveCount(100);
  expect(await renderedEntries.evaluateAll(rows => new Set(rows.map(row => row.getAttribute('data-project'))).size)).toBe(1);
  expect(decodeURIComponent(new URL(page.url()).hash)).toContain('projects:Agent Studio');
  await page.getByTestId('feed-project-all').click();
  await expect(page).toHaveURL(/#\/feed$/);

  const [filters, stream, detail] = await Promise.all([
    page.getByTestId('orchestrator-feed-filters').boundingBox(),
    page.getByTestId('orchestrator-feed-stream').boundingBox(),
    page.getByTestId('orchestrator-feed-detail').boundingBox(),
  ]);
  if (!filters || !stream || !detail) throw new Error('Feed panes did not render');
  expect(stream.y).toBeGreaterThanOrEqual(filters.y + filters.height - 4);
  expect(detail.x).toBeGreaterThan(stream.x + stream.width - 4);

  await renderedEntries.nth(20).click();
  const selectedSummary = await page.getByTestId('orchestrator-feed-detail').getByRole('heading', { level: 3 }).textContent();
  entries = [{
    ...entries[0],
    ts: new Date(Date.now() + 60_000).toISOString(),
    summary: 'Live alert arrived without replacing the selected detail',
  }, ...entries];
  await page.getByTestId('orchestrator-refresh').click();
  await expect(page.getByTestId('orchestrator-feed-detail').getByRole('heading', { level: 3 }))
    .toHaveText(selectedSummary ?? '');

  await page.getByTestId('orchestrator-feed-stream').evaluate(element => { element.scrollTop = 0; });

  const output = evidenceDir(testInfo);
  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await page.screenshot({
      path: join(output, `activity-chronology-after-wide-${theme}--mocked.png`),
      fullPage: false,
    });
  }

  // Below 820 px the sidebar is a closed drawer, so the feed takes the width.
  await page.setViewportSize({ width: 760, height: 1000 });
  await expect(page.getByTestId('studio-sidebar')).toBeHidden();
  await expect(page.getByTestId('global-orchestrator-scope')).toBeVisible();
  await expect(page.getByTestId('global-orchestrator-model')).toBeVisible();
  await expect(page.getByTestId('global-orchestrator-booted')).toBeVisible();
  await expect(page.getByTestId('global-orchestrator-command')).toBeVisible();
  expect((await globalStatus.boundingBox())?.height).toBeLessThanOrEqual(40);
  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await expect(page.getByTestId('orchestrator-feed')).toBeVisible();
    await page.screenshot({
      path: join(output, `activity-chronology-after-narrow-${theme}--mocked.png`),
      fullPage: false,
    });
  }

  await page.goto('/#/feed&filters=projects%3ARunbook', { waitUntil: 'domcontentloaded' });
  // A shared hash URL is an entry contract. Reload to model opening it in a
  // fresh tab instead of a same-document hash change in the existing SPA.
  await page.reload({ waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('orchestrator-feed-entry').first()).toHaveAttribute('data-project', 'Runbook');
  await expect(page.getByTestId('feed-kind-all')).toHaveClass(/orch-feed__filter--active/);
  await page.reload({ waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page).toHaveURL(/#\/feed&filters=projects%3ARunbook$/);
  await expect(page.getByTestId('orchestrator-feed')).toHaveAttribute('data-mode', 'embedded');
  await expect(page.getByTestId('orchestrator-feed-entry').first()).toHaveAttribute('data-project', 'Runbook');
  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

/** The list as the server sends it: shortened rows, a tag, and 304 for the same tag. */
async function mockFeed(page: Page, onFeed: () => void = () => undefined): Promise<void> {
  const rows = ['Loads', 'Fails'].map((name, index) => ({
    ...buildEntries()[index + 3], topic: `text-${name}`, summary: `${name} ${'summary '.repeat(23)}…`,
    reasoning: `${name} ${'reason '.repeat(33)}…`, truncated: true, textId: name,
  }));
  await mockStudio(page, () => rows);
  await page.route('**/cycle-time**', route => route.fulfill({ status: 503, json: {} }));
  await page.route(`**${FEED}`, route => {
    onFeed();
    return route.request().headers()['if-none-match'] === '"feed-1"'
      ? route.fulfill({ status: 304, headers: { ETag: '"feed-1"' } })
      : route.fulfill({ json: { entries: rows }, headers: { ETag: '"feed-1"' } });
  });
}

test('an opened entry loads its full text; a failed request keeps the shortened text and says so', async ({ page }, testInfo) => {
  await mockFeed(page);
  let release: () => void = () => undefined;
  const held = new Promise<void>(done => { release = done; });
  await page.route(`**${FEED}/entry**`, async route => {
    const id = new URL(route.request().url()).searchParams.get('textId');
    if (id === 'Fails') return route.fulfill({ status: 500, json: { error: 'unavailable' } });
    await held;
    return route.fulfill({ json: { summary: 'The complete summary.', reasoning: 'The complete reason.' } });
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/feed', { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);

  const rows = page.getByTestId('orchestrator-feed-entry');
  const summary = page.getByTestId('orchestrator-detail-summary');
  const reasoning = page.getByTestId('orchestrator-detail-reasoning');
  const error = page.getByTestId('orchestrator-detail-text-error');
  await expect(rows).toHaveCount(2);
  await rows.nth(0).click();
  await expect(summary).toContainText('Loads summary');
  await expect(reasoning).toContainText('Loads reason');
  await expect(error).toHaveCount(0);
  release();
  await expect(summary).toHaveText('The complete summary.');
  await expect(reasoning).toHaveText('The complete reason.');

  await rows.nth(1).click();
  await expect(error).toHaveText('The full text could not be loaded.');
  await expect(summary).toContainText('Fails summary');
  await expect(reasoning).toContainText('Fails reason');
  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await error.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(evidenceDir(testInfo), `text-error-${theme}.png`) });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  await error.scrollIntoViewIfNeeded();
  await page.screenshot({ path: join(evidenceDir(testInfo), 'text-error-390-dark.png') });
});

test('only the Activity view polls the feed', async ({ page }, testInfo) => {
  let requests = 0;
  await mockFeed(page, () => { requests += 1; });
  await page.clock.install();
  const counts: Record<string, number> = {};
  for (const [name, hash] of [
    ['Insights', '#/insights'], ['Progress', '#/progress'], ['Team', '#/team'], ['Board', '#/board'], ['Activity', '#/feed'],
  ]) {
    await page.goto(`/${hash}`, { waitUntil: 'domcontentloaded' });
    await expect(page.locator('app-studio-shell')).toBeVisible();
    requests = 0;
    // Six poll intervals; each step lets the previous answer arrive first.
    for (let step = 0; step < 6; step += 1) {
      await page.clock.runFor(10_000);
      await page.evaluate(() => new Promise<void>(done => queueMicrotask(done)));
    }
    counts[name] = requests;
  }
  await testInfo.attach('feed-requests-per-minute', { body: JSON.stringify(counts), contentType: 'application/json' });
  console.log(`feed requests per minute: ${JSON.stringify(counts)}`);
  expect(counts).toMatchObject({ Insights: 0, Progress: 0, Team: 0, Board: 0 });
  expect(counts['Activity']).toBeGreaterThan(0);
});

import { expect, test, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { dismissDevErrorDialog, setTheme, type Theme } from '../helpers/theme';
import { openProjectDestination, openProjectsPage } from '../helpers/studio-nav';

const results = process.env.JOB_RESULTS_DIR
  ? join(process.env.JOB_RESULTS_DIR, 'screenshots')
  : join(__dirname, '..', '..', 'test-results', 'project-onboarding-basics-screenshots');

interface ProjectFixture {
  sourceType: 'local-folder';
  id: string;
  displayName: string;
  shortCode: string;
  workspaceId: string;
  color: string;
  cliDefault: string | null;
  modelDefault: string | null;
  sortOrder: number;
  storageLocation: string;
  repositoryPath: string | null;
  rootPath: string | null;
  repositorySubfolder?: string | null;
  repositoryUrl: string | null;
  urls: {
    id: string;
    label: string;
    url: string;
    sortOrder: number;
    startRule: null;
  }[];
  archived: boolean;
  createdAt: string;
}

interface RegistryFixture {
  id: string;
  displayName: string;
  sortOrder: number;
  isDefault: boolean;
  color: string | null;
  createdAt: string;
  projects: ProjectFixture[];
}

const existingProject = (): ProjectFixture => ({
  sourceType: 'local-folder',
  id: 'PROJ-023',
  displayName: 'Existing Project',
  shortCode: 'EX',
  workspaceId: 'ws-default',
  color: '#569cd6',
  cliDefault: 'claude',
  modelDefault: null,
  sortOrder: 0,
  // Task storage belongs to the Agent Studio store, not to the checkout below.
  storageLocation: 'C:/AgentStudio/store/projects/PROJ-023/tasks',
  repositoryPath: 'C:/Projects/existing-project',
  rootPath: 'C:/Projects/existing-project/frontend',
  repositorySubfolder: 'frontend',
  repositoryUrl: 'https://github.com/example/existing-project',
  urls: [{
    id: 'repo',
    label: 'Repository',
    url: 'https://github.com/example/existing-project',
    sortOrder: 0,
    startRule: null,
  }],
  archived: false,
  createdAt: '2026-07-01T00:00:00Z',
});

/** The registry read, with and without the archived projects. */
const PROJECTS = /\/api\/v1\/projects(\?.*)?$/;

const REACHABLE = { connected: true, problem: null, repositories: [
  { name: 'example/billing-service', cloneUrl: 'https://github.com/example/billing-service.git', private: true, defaultBranch: 'main' },
  { name: 'example/existing-project', cloneUrl: 'https://github.com/example/existing-project.git', private: true, defaultBranch: 'develop' },
  { name: 'example/quality-studio', cloneUrl: 'https://github.com/example/quality-studio.git', private: true, defaultBranch: 'main' },
  { name: 'example/public-website', cloneUrl: 'https://github.com/example/public-website.git', private: false, defaultBranch: 'main' },
] };

function registryWith(project: ProjectFixture): RegistryFixture[] {
  return [{
    id: 'ws-default',
    displayName: 'Default',
    sortOrder: 0,
    isDefault: true,
    color: null,
    createdAt: '2026-01-01T00:00:00Z',
    projects: [project],
  }];
}

async function fulfillJson(route: Route, body: unknown, status = 200): Promise<void> {
  await route.fulfill({
    status,
    contentType: 'application/json',
    body: JSON.stringify(body),
  });
}

async function mockBootApis(page: Page, currentProject: () => ProjectFixture): Promise<void> {
  await page.route('**/hubs/v1/studio/negotiate**', (route) => fulfillJson(route, {
    negotiateVersion: 1,
    connectionId: 'project-onboarding',
    connectionToken: 'project-onboarding',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', (socket) => {
    socket.onMessage((message) => {
      if (typeof message === 'string' && message.includes('"protocol"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/healthz', (route) => fulfillJson(route, { status: 'healthy' }));
  await page.route(/\/api\/(v1\/studio\/)?auth\/status$/, (route) => fulfillJson(route, {
    profile: 'local',
    bootstrapRequired: false,
    authenticated: true,
    user: null,
  }));
  await page.route('**/api/crash-recovery/pending', (route) => fulfillJson(route, { pending: [] }));
  await page.route('**/api/watch-paths**', (route) => fulfillJson(route, [{
    name: currentProject().displayName,
    path: currentProject().repositoryPath,
    rootPath: currentProject().rootPath,
  }]));
  await page.route('**/api/v1/workspaces**', (route) => {
    if (route.request().method() !== 'GET') return route.continue();
    return fulfillJson(route, registryWith(currentProject()));
  });
  await page.route(PROJECTS, (route) => {
    if (route.request().method() !== 'GET') return route.continue();
    return fulfillJson(route, [currentProject()]);
  });
  await page.route('**/api/projects/settings*', (route) => fulfillJson(route, {
    [currentProject().displayName]: {
      maxParallelism: 1,
      pickupMode: 'auto',
      executionLocation: 'agent-runner-01',
    },
  }));
  await page.route('**/api/projects/execution-capability', (route) => fulfillJson(route, {
    localCodingAdmitted: true,
  }));
  await page.route('**/api/v1/management/github-app/repositories', (route) => fulfillJson(route, REACHABLE));
  await page.route('**/api/projects/*/snapshot', (route) => fulfillJson(route, {
    settings: {
      autoCommit: false,
      crashRecoveryEnabled: false,
      autoPushStrategy: 'never',
      runnerMode: null,
      orchestratorModel: null,
    },
    runnerStatus: null,
    orchestratorLogTail: [],
    orchestratorSession: null,
    paths: null,
    reviewDecisionsPending: [],
    runnerPendingDecisions: [],
    queueHealth: null,
  }));
  await page.route('**/api/projects/*/milestones*', route => fulfillJson(route, {
    milestones: [], days: [], summary: { unreadCount: 0, openCourseCorrections: [], autonomyShare: null,
      teamMemberDecisions: 0, ownerDecisions: 0, codeChangeByArea: [] },
  }));
  await page.route('**/api/projects/*/goals', route => fulfillJson(route, {
    projectName: currentProject().displayName, folder: '', count: 0, items: [], invalid: [],
  }));
  await page.route('**/api/projects/*/environments', route => fulfillJson(route, {
    project: currentProject().displayName, environments: [], promotions: [], failureCards: [],
  }));
  await page.route('**/api/projects/*/token-usage/summary', route => fulfillJson(route, {
    project: currentProject().displayName, hasData: false,
    lifetimeTotalTokens: 0, lifetimeJobTokens: 0, lifetimeSupportingTokens: 0, lifetimeOrchestratorTokens: 0, lifetimeCalls: 0,
    last24hTotalTokens: 0, last24hJobTokens: 0, last24hSupportingTokens: 0, last24hOrchestratorTokens: 0, last24hCalls: 0,
    last7dTotalTokens: 0, last7dJobTokens: 0, last7dSupportingTokens: 0, last7dOrchestratorTokens: 0, last7dCalls: 0,
    firstActivity: null, lastActivity: null, fetchedAt: new Date().toISOString(), disclaimer: '',
  }));
  await page.route('**/api/projects/*/brief-check', route => fulfillJson(route, {
    enabled: false, cliType: 'claude', model: '', thinkingLevel: '', configured: null,
  }));
  await page.route('**/api/projects/*/deploy/settings', route => fulfillJson(route, {
    deployClass: 'K1', holdAutomatic: false, quickChanges: 'off', quickChangesNote: null, canEdit: true,
  }));
  await page.route('**/api/projects/*/acceptance-rail', route => {
    if (route.request().method() !== 'GET') return route.continue();
    return fulfillJson(route, { enabled: false, canEdit: true });
  });
  await page.route('**/api/projects/*/green-deploy-release', route => fulfillJson(route, { enabled: false, canEdit: true }));
  await page.route('**/api/projects/*/voice-conversation', route => fulfillJson(route, { enabled: false, keyStored: false, canEdit: true }));
  await page.route('**/api/projects/*/daily-update/setting', route => fulfillJson(route, { enabled: false, canEdit: true }));
  await page.route('**/api/projects/*/morning-round/settings', route => fulfillJson(route, {
    enabled: false, days: 'working', start: '07:00', tokenLimit: 120000, tokensUsedToday: 0, nextRunUtc: null,
  }));
  await page.route('**/api/projects/*/morning-round', route => fulfillJson(route, {
    projectId: currentProject().id, date: null, members: [],
  }));
  await page.route('**/api/projects/*/morning-round/speech/setting', route => fulfillJson(route, { enabled: false, canEdit: false }));
  await page.route('**/api/projects/*/workload-identity/targets', route => fulfillJson(route, []));
  await page.route('**/api/projects/*/cli-modes', (route) => fulfillJson(route, {
    resolved: {}, overrides: {}, available: ['yolo', 'workspace-write'],
  }));
  await page.route('**/api/projects/*/cli-context-modes', (route) => fulfillJson(route, {
    resolved: {}, overrides: {}, available: ['clean', 'shared'],
  }));
  await page.route('**/api/v1/studio/board**', (route) => fulfillJson(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
    failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [],
    escalated: [], review: [], completed: [], archive: [], gitStateAt: null, stale: false,
  }));
  await page.route('**/api/tasks', (route) => fulfillJson(route, []));
  await page.route('**/api/v1/studio/runner/status**', (route) => fulfillJson(route, { projects: {} }));
  await page.route('**/api/runner/queue-starvation', (route) => fulfillJson(route, {
    active: false,
    waitingTaskCount: 0,
    availableSlots: 0,
    thresholdMinutes: 30,
    observedAt: new Date().toISOString(),
    oldestEnteredLaneAt: null,
    items: [],
  }));
  await page.route('**/api/v1/management/remote-hosts', route => fulfillJson(route, [codingRunnerSnapshot('agent-runner-01')]));
  await page.route('**/api/clients', (route) => fulfillJson(route, [{
    id: 'agent-runner-01',
    displayName: 'agent-runner-01',
    emoji: null,
    colour: null,
    kind: 'agent-instance',
    registeredAt: new Date(Date.now() - 10_000).toISOString(),
    lastSeenAt: new Date().toISOString(),
    tokenBudgetMonthly: null,
    notes: null,
    runnerGitStatus: 'ok',
    runnerGitDetail: null,
    runnerActiveSlots: 0,
    runnerAvailableSlots: 1,
  }]));
  await page.route('**/api/clients/agent-runner-01/telemetry**', (route) => fulfillJson(route, {
    clientId: 'agent-runner-01',
    window: '14d',
    points: [],
    findings: [],
  }));
  await page.route('**/api/clients/*/defaults', (route) => fulfillJson(route, {
    defaultCliType: 'claude',
    defaultModel: null,
    defaultThinkingLevel: null,
  }));
  await page.route('**/api/cli/quota/caps', (route) => fulfillJson(route, {
    defaultCapPct: 95,
    caps: {},
  }));
  await page.route('**/api/workspaces/ws-default/settings', (route) => fulfillJson(route, {
    orchestratorModel: null,
    orchestratorThinkingLevel: null,
    autonomyLevel: null,
    defaultOrchestratorModel: 'claude-sonnet-4-6',
    defaultAutonomyLevel: 2,
  }));
  await page.route('**/api/cli/*/models*', (route) => fulfillJson(route, {
    models: [], source: 'project-onboarding-basics-e2e',
  }));
  await page.route('**/api/dev-tools/flags', (route) => fulfillJson(route, {
    updateStableEnabled: false,
    deleteE2EJobsEnabled: false,
  }));
}

/**
 * The default workspace's "Add project" button in Settings > Workspaces, which
 * replaced the per-workspace "+" of the removed Projects page tree (AGT-5388).
 * The deep link skips the other settings sections, whose reads are not mocked.
 */
async function defaultWorkspaceAddProject(page: Page) {
  await page.goto('/');
  await dismissDevErrorDialog(page);
  await page.evaluate(() => { window.location.hash = '#/workspace/settings/workspaces'; });
  const management = page.getByTestId('workspace-management');
  await expect(management).toBeVisible({ timeout: 20_000 });
  const addProject = management.locator('[data-testid="settings-workspace-row"][data-workspace-id="ws-default"]')
    .getByTestId('settings-workspace-add-project');
  await expect(addProject).toBeVisible();
  return addProject;
}

async function openOnboarding(page: Page) {
  await (await defaultWorkspaceAddProject(page)).click();

  const dialog = page.getByTestId('onboard-project-dialog');
  await expect(dialog).toBeVisible();
  return dialog;
}

function codingRunnerSnapshot(id: string) {
  return {
    runnerId: id, name: id, lastSeenAt: new Date().toISOString(),
    capabilities: [{ key: 'executor:coding', isFresh: true, healthState: 'healthy', advertisedStatus: 'ready' }],
    hostAdmission: { admissionState: 'open' },
  };
}

function runnerClient(id: string) {
  return {
    id,
    displayName: id,
    emoji: null,
    colour: null,
    kind: 'agent-instance',
    registeredAt: new Date(Date.now() - 10_000).toISOString(),
    lastSeenAt: new Date().toISOString(),
    tokenBudgetMonthly: null,
    notes: null,
    runnerGitStatus: 'ok',
    runnerGitDetail: null,
    runnerActiveSlots: 0,
    runnerAvailableSlots: 1,
  };
}

/** Captures at both review widths and in both themes, and proves that nothing scrolls sideways. */
async function captureAll(page: Page, target: Locator, name: string, wholePage = false): Promise<void> {
  for (const [width, height] of [[1400, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] satisfies Theme[]) {
      await setTheme(page, theme);
      const overflow = await target.evaluate((element) => [document.documentElement, element, ...element.querySelectorAll<HTMLElement>('*')]
        .filter(item => item.scrollWidth > item.clientWidth + 1 && ['auto', 'scroll', 'visible'].includes(getComputedStyle(item).overflowX)
          && getComputedStyle(item).display !== 'inline' && item.clientWidth > 0)
        .map(item => `${item.tagName}.${item.className}`));
      expect(overflow, `${name} at ${width}`).toEqual([]);
      await (wholePage ? page : target).screenshot({ path: join(results, `${name}-${width}-${theme}--mocked.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1400, height: 900 });
}

test.describe('project onboarding and editable project basics', () => {
  let project: ProjectFixture;

  test.beforeEach(async ({ page }) => {
    mkdirSync(results, { recursive: true });
    project = existingProject();
    await page.setViewportSize({ width: 1440, height: 900 });
    await mockBootApis(page, () => project);
  });

  test('creation opens setup and lists the second project without reloading watch paths', async ({ page }) => {
    test.setTimeout(120_000);
    const pageErrors: string[] = [];
    const consoleErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.location().url + ': ' + message.text()); });
    // Complete the new project's optional reads so the capture also audits browser errors.
    const batchSettings = {
      enabled: false, scope: 'code', planner: 'threshold', minimumSize: 2, maximumSize: 4,
      deadlineMinutes: 30, lookAheadMinutes: 15, urgentTags: [], riskPolicy: 'balanced',
      calibration: 'empirical', stacking: 'off', overlap: 'separate', reviewTestLevel: 'work-package',
      gateTimeoutMinutes: 90, preCheckEnabled: true, advisor: { mode: 'off', cliType: 'codex', timeoutSeconds: 45 },
    };
    const usage = { modelTokens: 0, modelCostUsd: 0, computeCoreHours: 0, hostingSlots: 0 };
    const reviewMetric = { median: null, p90: null, samples: 0, last7d: [], last30d: [] };
    const optionalReads: [string, unknown][] = [
      ['**/api/projects/*/deploy/lanes', { projectId: 'PROJ-023', releaseDepth: 0, columns: [] }],
      ['**/api/integrations/quality-studio/status**', { state: 'not-connected', configured: false, owner: true, repositoryId: null }],
      ['**/api/projects/*/quality-studio', { connected: false, repositoryId: null, state: 'not-registered', reason: null }],
      ['**/api/projects/*/workbenches**', { projectName: 'Second Project', includesHistory: true, count: 0, items: [] }],
      ['**/api/projects/*/quota-wait-policy', { enabled: false, thresholdMinutes: 30, source: 'global', projectEnabled: null,
        projectThresholdMinutes: null, globalEnabled: false, globalThresholdMinutes: 30 }],
      ['**/api/projects/*/incident-webhook', { configured: false, destination: '' }],
      ['**/api/projects/*/batch-gate', { settings: batchSettings, limits: { hardMaximumSize: 8 } }],
      ['**/api/projects/*/batch-gate/state**', { plan: { decision: 'disabled', reason: 'Batch verification is disabled.',
        targetSize: 0, proposedMembers: [], upcoming: [] }, pending: [], batches: [], members: {} }],
      ['**/api/projects/*/autonomy', { level: 2 }],
      // The project page opens on its overview before its Settings destination.
      ['**/api/projects/*/throughput', { project: 'Second Project', capturedAt: '2026-11-23T00:00:00Z',
        completedLast24h: 0, completedLast7d: 0, recentCompletions: [] }],
      ['**/api/projects/*/deployment/summary', { project: 'Second Project', available: false, reason: 'No history.',
        source: 'logs/stable-restarts.jsonl', lastDeployment: null, pendingCount: null, pendingCommits: [] }],
      ['**/api/projects/*/visual-evidence', { project: 'Second Project', capturedAt: '2026-11-23T00:00:00Z',
        unseenCount: 0, items: [] }],
      ['**/api/projects/*/wiki/pulse**', { projectName: 'Second Project', baseDir: '/store/projects/PROJ-024',
        exists: true, generatedAtUtc: '2026-11-23T00:00:00Z', feed: { available: true, reason: null, items: [] },
        inbox: { available: true, reason: null, count: 0, items: [] },
        drift: { available: true, reason: null, overallGrade: 'Fresh', areas: [], counts: { fresh: 0, aging: 0, stale: 0, graded: 0 } },
        critical: { available: true, reason: null, count: 0, overallGrade: 'none', items: [] } }],
      ['**/api/projects/*/token-usage/reviews**', { deliveryTokens: reviewMetric, deliveryUsd: reviewMetric,
        roundsUntilAcceptance: reviewMetric, tokensPerAcceptedCard: reviewMetric, usdPerAcceptedCard: reviewMetric,
        reviewSharePercent: reviewMetric, byStepTokens: {}, byStepUsd: {}, byModelLevelTokens: {}, byModelLevelUsd: {},
        acceptedCards: [], reviews: [], warning: null }],
      ['**/api/projects/PROJ-024/server-checkout', { projectId: 'PROJ-024', state: 'present', step: null,
        repositoryUrl: null, repositoryPath: '/work/second-project', branch: 'main', error: null }],
      ['**/api/projects/PROJ-024/url-suggestions', []],
      ['**/api/workspaces/ws-default/projects/PROJ-024/quota', { workspaceId: 'ws-default', projectId: 'PROJ-024',
        weekStartUtc: '2026-11-23T00:00:00Z', weekEndUtc: '2026-11-30T00:00:00Z', limits: null,
        usage, remaining: usage, status: 'ok', biggestConsumers: [], biggestProjects: [], dailyTrend: [],
        meterComplete: true, overrideActive: false, codingAllowed: true, hostingAllowed: true, message: null }],
    ];
    for (const [pattern, body] of optionalReads) await page.route(pattern, route => fulfillJson(route, body));
    const first = existingProject();
    let created: ProjectFixture | null = null;
    const allProjects = () => created ? [first, created] : [first];
    await page.route('**/api/projects/settings*', route => fulfillJson(route, Object.fromEntries(allProjects().map(item => [item.displayName, {
      localCodingAdmitted: true, pickupMode: 'manual', executionLocation: 'agent-runner-01',
    }]))));
    // Deliberately keep watch paths stale, as they were in the playthrough.
    await page.route('**/api/watch-paths**', route => fulfillJson(route, [{
      name: first.displayName, path: first.storageLocation, rootPath: first.rootPath,
    }]));
    await page.route('**/api/v1/workspaces**', route => fulfillJson(route, [{
      ...registryWith(first)[0], projects: allProjects(),
    }]));
    await page.route(PROJECTS, route => {
      if (route.request().method() === 'GET') return fulfillJson(route, allProjects());
      const body = route.request().postDataJSON();
      created = { ...first, ...body, id: 'PROJ-024', storageLocation: '/store/projects/PROJ-024/tasks',
        urls: [], repositoryUrl: null, repositoryPath: '/work/second-project', rootPath: '/work/second-project' };
      return fulfillJson(route, created, 201);
    });
    await page.route('**/api/projects/PROJ-024', route => {
      if (route.request().method() !== 'PUT' || !created) return route.fallback();
      const changes = route.request().postDataJSON();
      created = { ...created, ...changes, urls: [{ id: 'repo', label: 'Repository', url: changes.repositoryUrl, sortOrder: 0, startRule: null }] };
      return fulfillJson(route, created);
    });
    await page.route('**/api/projects/*/build-profile', route => fulfillJson(route, {
      profile: null, gateApplicable: false, verifyPlan: { source: 'none', commands: [] },
    }));
    await page.route('**/api/projects/*/execution', route => fulfillJson(route, {
      valid: false, issues: [], source: 'integration-branch', repositoryDefinition: null, branch: 'main',
    }));
    await page.route('**/api/projects/*/pipeline-definition', route => fulfillJson(route, {
      exists: false, valid: true, issues: [],
    }));
    await page.route('**/api/projects/*/execution/proposal-preview', route => fulfillJson(route, {
      detectedStacks: ['node'], reasoning: 'Stack detection found package.json.',
      definition: 'schemaVersion: 1', prepareScript: '#!/bin/sh',
      reviewCommands: { build: ['npm run build'], test: ['npm test'], lint: ['npm run lint'] },
    }));
    await page.route('**/api/projects/*/checkout/status', route => fulfillJson(route, {
      status: 'up-to-date', branch: 'main', behind: 0, dirtyFiles: [], lockFile: null,
    }));
    let savedBranch: unknown;
    await page.route('**/api/projects/*/integration-branch', route => {
      savedBranch = route.request().postDataJSON();
      return fulfillJson(route, { integrationBranch: 'develop' });
    });
    const dialog = await openOnboarding(page);
    await dialog.getByTestId('onboard-project-display-name').fill('Second Project');
    await dialog.getByTestId('onboard-project-short-code').fill('SP');
    await dialog.getByTestId('onboard-project-repository-choice-folder').click();
    await dialog.getByTestId('onboard-project-repository-folder').fill('/work/second-project');
    await dialog.getByTestId('onboard-project-more').click();
    await dialog.getByTestId('onboard-project-runner').selectOption('local');
    await dialog.getByTestId('onboard-project-submit').click();
    await dialog.getByTestId('onboard-project-open-settings').click();
    await expect(dialog).not.toBeVisible();
    const setup = page.getByTestId('project-settings-panel');
    await expect(setup).toBeVisible();
    await expect(setup.getByText('Finish project setup')).toBeVisible();
    await setup.getByRole('link', { name: /^Repository URL/ }).click();
    const repositoryUrl = setup.getByTestId('project-basics-repository-url');
    await expect(repositoryUrl).toBeFocused();
    await repositoryUrl.fill('https://github.com/example/second-project');
    await setup.getByTestId('project-basics-save').click();
    await expect(setup.getByTestId('project-basics-save-success')).toBeVisible();
    await page.getByRole('tab', { name: 'Overview' }).click();
    await expect(setup.getByText('Finish project setup')).toHaveCount(0);
    await page.getByRole('tab', { name: 'General' }).click();
    await expect(setup.getByTestId('project-basics-display-name')).toHaveValue('Second Project');
    await setup.getByTestId('project-basics-short-code').fill('NEW');
    await setup.getByRole('button', { name: 'Discard changes' }).click();
    await expect(setup.getByTestId('project-basics-short-code')).toHaveValue('SP');
    await page.getByRole('tab', { name: 'Repository' }).click();
    await expect(setup.getByTestId('project-integration-branch-input')).toHaveAttribute('placeholder', 'origin/HEAD');
    await setup.getByTestId('project-integration-branch-input').fill('develop');
    await setup.getByTestId('project-basics-save').click();
    await expect.poll(() => savedBranch).toEqual({ branch: 'develop' });
    await page.getByRole('tab', { name: 'Execution and quota' }).click();
    await expect(setup.getByTestId('execution-definition-preview')).toContainText('Build profile for node');
    await expect(setup.getByTestId('execution-definition-preview')).toContainText('npm test');
    await expect(setup.getByTestId('project-pickup-mode-control')).toBeAttached();
    await expect(setup.getByTestId('project-execution-host-select')).toBeAttached();
    // The Projects page portfolio lists the new project, and its Settings destination is independently usable.
    const projects = await openProjectsPage(page);
    await expect(projects.getByRole('button', { name: 'Open project Second Project', exact: true })).toBeVisible();
    await openProjectDestination(page, 'Second Project', 'settings');
    await expect(page.getByTestId('studio-nav-projects')).toHaveAttribute('aria-current', 'page');
    await expect(setup).toBeVisible();
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 900 });
      if (width === 390) await expect(page.getByTestId('project-phone-nav-button')).toHaveText('Settings');
      for (const theme of ['light', 'dark'] satisfies Theme[]) {
        await setTheme(page, theme);
        await setup.getByTestId('project-settings-title').scrollIntoViewIfNeeded();
        await page.screenshot({ path: join(results, `project-setup-round2-${width}-${theme}--mocked.png`) });
        if (width === 390) await setup.getByRole('combobox', { name: 'Project settings topic' }).selectOption('settings/execution');
        else await page.getByRole('tab', { name: 'Execution and quota' }).click();
        await expect(setup.getByTestId('execution-definition-preview')).toBeInViewport();
        await page.screenshot({ path: join(results, `project-setup-round2-verify-${width}-${theme}--mocked.png`) });
        await setup.getByTestId('project-settings-title').scrollIntoViewIfNeeded();
        await setup.getByTestId('project-pickup-mode-control').scrollIntoViewIfNeeded();
        await expect(setup.getByTestId('project-pickup-mode-control')).toBeInViewport();
        await page.screenshot({ path: join(results, `project-setup-round2-host-${width}-${theme}--mocked.png`) });
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      }
    }
    writeFileSync(join(results, 'project-setup-capture-report.json'), JSON.stringify({ pageErrors, consoleErrors, horizontalOverflow: false }, null, 2));
    expect(pageErrors).toEqual([]);
    expect(consoleErrors).toEqual([]);
  });

  for (const registeredRunnerCount of [0, 2]) {
    test(`opening project onboarding stays responsive with ${registeredRunnerCount} registered runners`, async ({ page }) => {
      let countOpeningRequests = false;
      let workspaceRequests = 0;
      let clientRequests = 0;
      let releaseClients!: () => void;
      const clientResponseGate = new Promise<void>((resolve) => { releaseClients = resolve; });
      const clients = Array.from({ length: registeredRunnerCount }, (_, index) =>
        runnerClient(`agent-runner-0${index + 1}`));

      await page.route('**/api/v1/workspaces**', (route) => {
        if (route.request().method() !== 'GET') return route.fallback();
        if (countOpeningRequests) workspaceRequests++;
        return fulfillJson(route, registryWith(project));
      });
      await page.route('**/api/v1/management/remote-hosts', route => fulfillJson(route, clients.map(client => codingRunnerSnapshot(client.id))));
      await page.route('**/api/clients', async (route) => {
        if (countOpeningRequests) {
          clientRequests++;
          await clientResponseGate;
        }
        await fulfillJson(route, clients);
      });

      const addProject = await defaultWorkspaceAddProject(page);
      countOpeningRequests = true;
      await addProject.click();
      const dialog = page.getByTestId('onboard-project-dialog');
      await expect(dialog).toBeVisible();

      let timeout: ReturnType<typeof setTimeout> | undefined;
      const responsive = await Promise.race([
        page.evaluate(() => performance.now()).then(() => true),
        new Promise<boolean>((resolve) => { timeout = setTimeout(() => resolve(false), 1_000); }),
      ]);
      clearTimeout(timeout);
      expect(responsive).toBe(true);
      await expect.poll(() => workspaceRequests).toBe(1);
      await expect.poll(() => clientRequests).toBe(1);

      await dialog.getByTestId('onboard-project-display-name').fill('Unfinished project');
      await dialog.getByTestId('onboard-project-short-code').fill('UP');
      releaseClients();
      await dialog.getByTestId('onboard-project-more').click();
      const runner = dialog.getByTestId('onboard-project-runner');
      if (registeredRunnerCount === 2) {
        await expect(runner.locator('option[value="agent-runner-02"]')).toBeAttached();
      } else {
        await expect(runner.locator('option[value="agent-runner-01"]')).toHaveCount(0);
      }
      await expect(dialog.getByTestId('onboard-project-display-name')).toHaveValue('Unfinished project');
      await expect(dialog.getByTestId('onboard-project-short-code')).toHaveValue('UP');
      expect(workspaceRequests).toBe(1);
      expect(clientRequests).toBe(1);
    });
  }

  test('retired Project Sources deep-link lands on Settings Overview', async ({ page }) => {
    await page.goto('/#/workspace/settings/project-sources');
    await dismissDevErrorDialog(page);

    await expect(page.getByTestId('workspace-settings-models-panel')).toBeVisible();
    await expect.poll(() => new URL(page.url()).hash).toBe('#/workspace/settings');
    await expect(page.getByTestId('workspace-settings-rail-overview')).toHaveAttribute('aria-current', 'page');
    await expect(page.getByTestId('workspace-settings-rail-project-sources')).toHaveCount(0);
    await expect(page.getByTestId('workspace-project-sources')).toHaveCount(0);
    await expect(page.getByTestId('project-source-local-folder')).toHaveCount(0);
  });

  test('a project needs four inputs, and the rest waits behind one closed line', async ({ page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize({ width: 1400, height: 900 });
    const dialog = await openOnboarding(page);
    await expect(dialog.locator('input:visible, select:visible')).toHaveCount(4);
    await expect(dialog.getByTestId('onboard-project-workspace')).toHaveValue('ws-default');
    await captureAll(page, dialog, 'dialog-start', true);

    // Typed key by key: a name holds spaces.
    await dialog.getByTestId('onboard-project-display-name').pressSequentially('Quality Studio');
    await expect(dialog.getByTestId('onboard-project-display-name')).toHaveValue('Quality Studio');
    await expect(dialog.getByTestId('onboard-project-short-code')).toHaveValue('QS');
    const repository = dialog.getByTestId('onboard-project-repository-url');
    await repository.click();
    const options = dialog.getByTestId('onboard-project-repository-option');
    await expect(options).toHaveCount(4);
    await expect(options.filter({ hasText: 'example/existing-project' })).toContainText('In project Existing Project');
    await captureAll(page, dialog, 'dialog-repositories', true);
    await repository.fill('quality');
    await expect(options).toHaveCount(1);
    await repository.press('ArrowDown');
    await repository.press('Enter');
    await expect(repository).toHaveValue('https://github.com/example/quality-studio.git');
    await expect(dialog.getByTestId('onboard-project-repository-list')).toHaveCount(0);
    await expect(dialog.getByTestId('onboard-project-more-summary')).toHaveText('main, runner agent-runner-01, Claude Code');
    await captureAll(page, dialog, 'dialog-filled', true);
    await dialog.getByTestId('onboard-project-more').click();
    await captureAll(page, dialog, 'dialog-more-options', true);
  });

  test('progress shows the copy running, failed with one action, and done with the first card next', async ({ page }) => {
    test.setTimeout(120_000);
    let state: Record<string, unknown> = { state: 'running', step: 'clone', error: null, repositoryPath: null };
    let starts = 0;
    let created: ProjectFixture | null = null;
    const url = 'https://github.com/example/quality-studio.git';
    await page.route('**/api/v1/workspaces**', route => fulfillJson(route, [{
      ...registryWith(project)[0], projects: created ? [project, created] : [project],
    }]));
    await page.route(PROJECTS, route => {
      if (route.request().method() === 'GET') return fulfillJson(route, created ? [project, created] : [project]);
      created = { ...existingProject(), id: 'PROJ-024', displayName: 'Quality Studio', shortCode: 'QS', repositoryPath: null, rootPath: null,
        repositorySubfolder: null, repositoryUrl: url, urls: [], storageLocation: '/store/projects/PROJ-024/tasks' };
      return fulfillJson(route, created, 201);
    });
    await page.route('**/api/projects/PROJ-024/server-checkout', route => {
      if (route.request().method() === 'POST') {
        starts++;
        state = { state: 'running', step: 'clone', error: null, repositoryPath: null };
      }
      return fulfillJson(route, { projectId: 'PROJ-024', repositoryUrl: url, branch: 'main', ...state });
    });
    const dialog = await openOnboarding(page);
    await dialog.getByTestId('onboard-project-display-name').fill('Quality Studio');
    await dialog.getByTestId('onboard-project-repository-url').fill(url);
    await dialog.getByTestId('onboard-project-submit').click();
    const copy = dialog.getByTestId('onboard-project-step-repository');
    await expect(dialog.getByTestId('onboard-project-step-project')).toHaveAttribute('data-state', 'done');
    await expect(copy).toHaveAttribute('data-state', 'running');
    await expect(dialog.getByTestId('onboard-project-step-runner')).toHaveAttribute('data-state', 'done');
    await captureAll(page, dialog, 'progress-running', true);

    state = { state: 'failed', step: null, repositoryPath: null, error: 'The GitHub App has no access to example/quality-studio. Give it access on GitHub, then try again.' };
    await expect(copy).toHaveAttribute('data-state', 'failed');
    await expect(copy).toContainText('The GitHub App has no access');
    await expect(dialog.locator('.btn--primary')).toHaveText(['Try again']);
    await captureAll(page, dialog, 'progress-failed', true);
    await copy.getByRole('button').click();
    await expect.poll(() => starts).toBe(2);

    state = { state: 'ready', step: null, error: null, repositoryPath: '/store/repository-checkouts/PROJ-024' };
    await expect(copy).toHaveAttribute('data-state', 'done');
    await expect(dialog.locator('.btn--primary')).toHaveText(['Create the first card']);
    await captureAll(page, dialog, 'progress-done', true);
    await dialog.getByTestId('onboard-project-first-card').click();
    await expect(dialog).toHaveCount(0);
    await expect(page.getByTestId('create-title')).toBeVisible();
    await expect(page.getByTestId('create-project-select').locator('option:checked')).toHaveText('Quality Studio');
  });

  test('the settings show the missing step and all basics without scrolling', async ({ page }) => {
    test.setTimeout(120_000);
    project = { ...project, repositoryPath: null, rootPath: null, repositorySubfolder: null };
    await page.route('**/api/projects/*/build-profile', route => fulfillJson(route, {
      profile: null, gateApplicable: false, verifyPlan: { source: 'none', commands: [] },
      verifyDefinition: { state: 'checkout-missing', path: '.agent-studio/project.yml', message: null,
        exampleStack: null, exampleDefinition: null, examplePrepareScript: null },
    }));
    await page.route('**/api/projects/PROJ-023/server-checkout', route => fulfillJson(route, { projectId: 'PROJ-023', state: 'missing',
      step: null, repositoryUrl: project.repositoryUrl, repositoryPath: null, branch: null, error: null }));
    await page.setViewportSize({ width: 1400, height: 900 });
    await page.goto('/#/projects/existing-project/settings');
    await dismissDevErrorDialog(page);
    const panel = page.getByTestId('project-settings-panel');
    const step = panel.getByTestId('server-checkout-notice');
    await expect(step.getByTestId('server-checkout-create')).toBeInViewport({ ratio: 1 });
    const rows = panel.getByTestId('project-settings-basics').getByRole('link');
    await expect(rows).toHaveCount(6);
    for (const row of await rows.all()) await expect(row).toBeInViewport({ ratio: 1 });
    expect((await step.boundingBox())!.y).toBeLessThan((await rows.first().boundingBox())!.y);
    await captureAll(page, panel, 'settings-overview', true);

    await rows.filter({ hasText: 'Repository' }).first().click();
    await expect(panel.getByTestId('project-basics-repository-url')).toBeFocused();
    await expect(panel.getByTestId('server-checkout-notice')).toHaveCount(1);
    await expect(panel.getByTestId('project-basics-checkout-state')).toContainText('No server checkout');
    await captureAll(page, panel, 'settings-repository-missing', true);
  });

  test('fresh checkout requires a coding runner before the first card', async ({ page }) => {
    let projectCreated = false;
    await page.route(PROJECTS, route => {
      if (route.request().method() === 'POST') projectCreated = true;
      return fulfillJson(route, [project]);
    });
    await page.route('**/api/projects/execution-capability', route => fulfillJson(route, {
      localCodingAdmitted: false,
    }));

    await page.route('**/api/clients', route => fulfillJson(route, []));
    await page.route('**/api/v1/management/remote-hosts', route => fulfillJson(route, []));
    const dialog = await openOnboarding(page);
    await dialog.getByTestId('onboard-project-display-name').fill('Fresh Checkout');
    await dialog.getByTestId('onboard-project-repository-url').fill('https://github.com/example/quality-studio.git');
    await expect(dialog.getByTestId('onboard-project-runner')).toHaveCount(0);
    await dialog.getByTestId('onboard-project-submit').click();
    const runner = dialog.getByTestId('onboard-project-runner');
    await expect(runner).toBeFocused();
    await expect(runner.locator('option[value="local"]')).toHaveJSProperty('disabled', true);
    await expect(runner.locator('option[value="local"]')).toHaveText('Local host (Local coding is disabled)');
    await expect(dialog.getByTestId('onboard-project-runner-required')).toContainText('Start a runner host');
    expect(projectCreated).toBe(false);
    await captureAll(page, dialog, 'dialog-runner-required', true);
  });

  test('new repository mode submits owner, visibility and template without local paths', async ({ page }) => {
    test.setTimeout(120_000);
    let submitted: Record<string, unknown> | null = null;
    await page.route(PROJECTS, async (route) => {
      if (route.request().method() !== 'POST') return route.fallback();
      submitted = route.request().postDataJSON() as Record<string, unknown>;
      await fulfillJson(route, { ...existingProject(), id: 'PROJ-024', displayName: 'Fresh Site' }, 201);
    });
    await (await defaultWorkspaceAddProject(page)).dispatchEvent('click');
    const dialog = page.getByTestId('onboard-project-dialog');
    await expect(dialog).toBeVisible({ timeout: 30_000 });
    await dialog.getByTestId('onboard-project-repository-choice-create').click();
    await expect(dialog.getByTestId('onboard-project-repository-folder')).toHaveCount(0);
    await dialog.getByTestId('onboard-project-display-name').fill('Fresh Site');
    await dialog.getByTestId('onboard-project-repository-owner').fill('my-org');
    await dialog.getByTestId('onboard-project-repository-name').fill('fresh-site');
    await dialog.getByTestId('onboard-project-repository-visibility').selectOption('public');
    const templates = dialog.getByTestId('onboard-project-repository-template');
    await expect(templates.locator('option')).toHaveText([
      'Static web app', 'Container web service', 'Web app with login and database',
    ]);
    await templates.selectOption('web-app');
    await expect(dialog.getByTestId('onboard-project-submit')).toBeEnabled();
    await captureAll(page, dialog, 'dialog-new-repository', true);
    await dialog.getByTestId('onboard-project-submit').click();
    await expect.poll(() => submitted).not.toBeNull();
    expect(submitted).toMatchObject({
      createRepository: {
        owner: 'my-org', name: 'fresh-site', visibility: 'public', template: 'web-app',
      },
    });
    expect(submitted).not.toHaveProperty('repositoryPath');
    expect(submitted).not.toHaveProperty('repositoryUrl');
  });

  test('wrong entries name their field, and Create project leads to the first of them', async ({ page }) => {
    const dialog = await openOnboarding(page);
    const field = (id: string) => dialog.getByTestId(`onboard-project-${id}`);
    await field('display-name').fill('Quality Studio');
    await field('short-code').fill('1');
    await field('repository-url').fill('ssh://git@example.com/quality-studio.git');
    await field('repository-url').blur();
    await field('more').click();
    await field('subfolder').fill('../frontend');
    await field('subfolder').blur();
    await field('integration-branch').fill('bad..name');
    for (const id of ['short-code', 'repository-url', 'subfolder', 'integration-branch'])
      await expect(field(id)).toHaveAttribute('aria-invalid', 'true');
    await field('submit').click();
    await expect(field('short-code')).toBeFocused();
    await field('short-code').fill('QS');
    await field('submit').click();
    await expect(field('repository-url')).toBeFocused();
    await field('repository-url').fill('https://github.com/example/quality-studio');
    await field('more').click();
    await field('submit').click();
    await expect(field('integration-branch')).toBeFocused();
    await field('integration-branch').fill('develop');
    await field('subfolder').fill('frontend');
    for (const id of ['short-code', 'repository-url', 'subfolder', 'integration-branch'])
      await expect(field(id)).not.toHaveAttribute('aria-invalid', 'true');
  });

  test('POST sends project basics and runner but never chooses task-store placement', async ({ page }) => {
    let submitted: Record<string, unknown> | null = null;
    await page.route(PROJECTS, async (route) => {
      if (route.request().method() !== 'POST') return route.fallback();
      submitted = route.request().postDataJSON() as Record<string, unknown>;
      await fulfillJson(route, {
        ...existingProject(),
        id: 'PROJ-024',
        displayName: submitted.displayName,
        shortCode: submitted.shortCode,
        workspaceId: submitted.workspaceId,
        color: submitted.color,
        cliDefault: submitted.cliDefault,
        modelDefault: submitted.modelDefault,
        storageLocation: 'C:/AgentStudio/store/projects/PROJ-024/tasks',
        repositoryPath: '/store/repository-checkouts/PROJ-024',
        rootPath: '/store/repository-checkouts/PROJ-024/frontend',
        repositoryUrl: submitted.repositoryUrl,
        urls: [{
          id: 'repo', label: 'Repository', url: String(submitted.repositoryUrl), sortOrder: 0, startRule: null,
        }],
      }, 201);
    });

    const dialog = await openOnboarding(page);
    await dialog.getByTestId('onboard-project-display-name').fill('Quality Studio');
    await dialog.getByTestId('onboard-project-short-code').fill('QS');
    await dialog.getByTestId('onboard-project-repository-url').fill('https://git.example.test/quality-studio');
    await dialog.getByTestId('onboard-project-more').click();
    await dialog.getByTestId('onboard-project-subfolder').fill('frontend');
    await dialog.getByTestId('onboard-project-submit').click();

    await expect(dialog.getByTestId('onboard-project-first-card')).toBeVisible();
    expect(submitted).toMatchObject({
      workspaceId: 'ws-default',
      displayName: 'Quality Studio',
      shortCode: 'QS',
      color: '#569cd6',
      cliDefault: 'claude',
      modelDefault: null,
      repositorySubfolder: 'frontend',
      repositoryUrl: 'https://git.example.test/quality-studio',
      executionRunner: 'agent-runner-01',
    });
    expect(submitted).not.toHaveProperty('repositoryPath');
    expect(submitted).not.toHaveProperty('rootPath');
    expect(submitted).not.toHaveProperty('sourceType');
    expect(submitted).not.toHaveProperty('storageLocation');
    expect(submitted).not.toHaveProperty('taskPath');
    expect(submitted).not.toHaveProperty('jobsPath');
  });

  for (const pending of [false, true]) {
    test(`Project Settings edits the same basics and sends a PUT payload (${pending ? 'running card' : 'idle runner'})`, async ({ page }) => {
      let submitted: Record<string, unknown> | null = null;
      let finishSave!: () => void;
      const pendingSave = new Promise<void>(resolve => { finishSave = resolve; });
      await page.route('**/api/projects/PROJ-023', async (route) => {
        if (route.request().method() !== 'PUT') return route.fallback();
        submitted = route.request().postDataJSON() as Record<string, unknown>;
        await pendingSave;
        project = {
          ...project,
          workspaceId: String(submitted.workspaceId),
          displayName: String(submitted.displayName),
          shortCode: String(submitted.shortCode),
          color: String(submitted.color),
          rootPath: `${project.repositoryPath}/${submitted.repositorySubfolder}`,
          repositorySubfolder: String(submitted.repositorySubfolder),
          repositoryUrl: String(submitted.repositoryUrl),
          urls: [{
            id: 'repo', label: 'Repository', url: String(submitted.repositoryUrl), sortOrder: 0, startRule: null,
          }],
        };
        await fulfillJson(route, { ...project, configurationAppliesAfterJobIds: pending ? ['active-card'] : [] });
      });

      await page.goto('/#/projects/existing-project/settings/repository');
      await dismissDevErrorDialog(page);

      const card = page.getByTestId('project-basics-card');
      await expect(card).toBeVisible();
      const path = card.getByTestId('project-basics-checkout-path');
      await expect(path).toHaveText('C:/Projects/existing-project');
      await expect(card.getByTestId('project-basics-checkout-copy')).toBeVisible();
      await expect(card.getByTestId('project-basics-more-options-summary')).toHaveText('Subfolder frontend');
      await expect(card.getByTestId('project-basics-repository-url')).toHaveValue(
        'https://github.com/example/existing-project',
      );

      await card.getByTestId('project-basics-more-options').click();
      await card.getByTestId('project-basics-subfolder').fill('apps/web');
      await card.getByTestId('project-basics-repository-url').fill('https://github.com/example/quality-studio-next');

      const save = card.getByTestId('project-basics-save');
      await expect(save).toBeEnabled();
      await save.click();

      await expect.poll(() => submitted).not.toBeNull();
      await expect(save).toHaveAttribute('data-pending-label', 'Saving project basics...');
      await expect(card).not.toContainText('Resolve the highlighted fields before saving.');
      finishSave();
      await expect(card.getByTestId('project-basics-save-success')).toHaveText(pending
        ? 'Saved. Changes apply after active-card finishes running.'
        : 'Saved. Changes are active for the next pickup.');
      expect(submitted).toMatchObject({
        workspaceId: 'ws-default',
        displayName: 'Existing Project',
        shortCode: project.shortCode,
        color: '#569cd6',
        repositorySubfolder: 'apps/web',
        repositoryUrl: 'https://github.com/example/quality-studio-next',
        clearRepositoryUrl: false,
        cliDefault: 'claude',
      });
      for (const key of ['storageLocation', 'repositoryPath', 'clearRepositoryPath', 'rootPath', 'clearRootPath'])
        expect(submitted).not.toHaveProperty(key);

      await expect(path).toHaveText('C:/Projects/existing-project');
      await expect(page.getByTestId('notification-message').filter({ hasText: 'Project basics saved.' })).toBeHidden({ timeout: 10000 });
      await page.setViewportSize({ width: 1440, height: 1100 });
      await card.scrollIntoViewIfNeeded();
      for (const theme of ['dark', 'light'] satisfies Theme[]) {
        await setTheme(page, theme);
        await card.screenshot({
          path: join(results, `project-basics-settings-saved-${pending ? 'deferred' : 'active'}-${theme}--mocked.png`),
        });
      }
      await page.setViewportSize({ width: 390, height: 844 });
      const feedback = card.getByTestId('project-basics-save-success');
      await feedback.scrollIntoViewIfNeeded();
      await expect(feedback).toBeInViewport();
      for (const theme of ['dark', 'light'] satisfies Theme[]) {
        await setTheme(page, theme);
        await page.screenshot({
          path: join(results, `project-basics-settings-saved-${pending ? 'deferred' : 'active'}-${theme}-phone--mocked.png`),
        });
      }
    });
  }

  test('Project Settings warns when a remotely routed project has no repository URL', async ({ page }) => {
    project = {
      ...project,
      repositoryUrl: null,
      urls: [],
    };

    await page.goto('/#/projects/existing-project/settings/repository');
    await dismissDevErrorDialog(page);

    const card = page.getByTestId('project-basics-card');
    const warning = card.getByTestId('project-remote-repository-warning');
    await expect(warning).toContainText('Remote execution is not claimable.');
    await expect(warning).toContainText('repositoryUrl is missing');
    await expect(warning).toContainText('agent-runner-01');

    for (const theme of ['dark', 'light'] satisfies Theme[]) {
      await setTheme(page, theme);
      await card.screenshot({
        path: join(results, `project-remote-repository-warning-${theme}--mocked.png`),
      });
    }
  });

  test('Project Settings shows checkout lag and syncs a clean checkout', async ({ page }) => {
    test.setTimeout(90_000);
    let syncRequests = 0;
    let synced = false;
    await page.route('**/api/projects/*/checkout/status', (route) => fulfillJson(route, {
      status: synced ? 'up-to-date' : 'behind', branch: 'develop', behind: synced ? 0 : 7,
      dirtyFiles: [], lockFile: null, reason: synced ? null : 'Checkout has not been synced.',
    }));
    await page.route('**/api/projects/*/checkout/sync', (route) => {
      syncRequests++;
      synced = true;
      return fulfillJson(route, {
        status: 'fast-forwarded', branch: 'develop', behind: 0, dirtyFiles: [], lockFile: null,
        reason: null,
      });
    });

    await page.goto('/#/projects/existing-project/settings/repository');
    await dismissDevErrorDialog(page);
    const card = page.getByTestId('project-basics-card');
    await expect(card.getByTestId('project-checkout-lag')).toContainText('7 commits behind origin', { timeout: 30_000 });
    for (const theme of ['dark', 'light'] satisfies Theme[]) {
      await setTheme(page, theme);
      await card.getByTestId('project-checkout-lag').screenshot({
        path: join(results, `project-checkout-lag-${theme}--mocked.png`),
      });
    }
    await card.getByTestId('project-checkout-sync').click();
    await expect.poll(() => syncRequests).toBe(1);
    await expect(card.getByTestId('project-checkout-lag')).toHaveCount(0);
  });

  test('Project Settings switches a clean default-branch checkout to develop', async ({ page }) => {
    test.setTimeout(90_000);
    let switchRequests = 0;
    await page.route('**/api/projects/*/checkout/status', route => fulfillJson(route, {
      status: 'not-checked-out', branch: 'develop', behind: 0,
      dirtyFiles: [], lockFile: null, reason: 'No checkout holds this branch.',
    }));
    await page.route('**/api/projects/*/checkout/switch', route => {
      switchRequests++;
      return fulfillJson(route, {
        status: 'switched', branch: 'develop', behind: 0,
        dirtyFiles: [], lockFile: null, reason: null,
      });
    });
    await page.goto('/#/projects/existing-project/settings/repository');
    await dismissDevErrorDialog(page);
    const card = page.getByTestId('project-basics-card');
    await expect(card.getByTestId('project-checkout-switch')).toHaveText('Switch checkout to develop');
    for (const theme of ['dark', 'light'] satisfies Theme[]) {
      await setTheme(page, theme);
      await card.getByTestId('project-checkout-status').screenshot({
        path: join(results, `project-checkout-switch-${theme}--mocked.png`),
      });
    }
    await card.getByTestId('project-checkout-switch').click();
    await expect.poll(() => switchRequests).toBe(1);
    await expect(card.getByTestId('project-checkout-status')).toHaveCount(0);
  });
});

import { expect, test, type Locator, type Page, type Route } from '@playwright/test';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * AGT-5388: the Projects page no longer carries the workspace tree, so
 * Settings > Workspaces is the one place to manage workspaces and projects.
 * One person creates a workspace, adds a project to it, renames both, moves
 * the project and deletes it, against a stateful registry fake.
 */

interface FakeProject {
  sourceType: 'local-folder';
  id: string;
  displayName: string;
  shortCode: string;
  workspaceId: string;
  color: string | null;
  cliDefault: string | null;
  modelDefault: string | null;
  sortOrder: number;
  storageLocation: string;
  repositoryPath: string | null;
  rootPath: string | null;
  repositoryUrl: string | null;
  urls: [];
  archived: boolean;
  createdAt: string;
}

interface FakeWorkspace {
  id: string;
  displayName: string;
  sortOrder: number;
  isDefault: boolean;
  color: string | null;
  createdAt: string;
}

const CREATED_AT = '2026-12-01T00:00:00Z';
const EMPTY_GROUPED = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
  failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [],
  escalated: [], completed: [], archive: [],
};

function fakeProject(id: string, displayName: string, shortCode: string, workspaceId: string): FakeProject {
  return {
    sourceType: 'local-folder', id, displayName, shortCode, workspaceId, color: null,
    cliDefault: 'claude', modelDefault: null, sortOrder: 0,
    storageLocation: `/store/projects/${id}/tasks`, repositoryPath: `/work/${shortCode.toLowerCase()}`,
    rootPath: null, repositoryUrl: null, urls: [], archived: false, createdAt: CREATED_AT,
  };
}

function json(route: Route, body: unknown, status = 200): Promise<void> {
  return route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

interface Registry {
  workspaces: FakeWorkspace[];
  projects: FakeProject[];
  created: { workspaceId?: string }[];
}

async function installRegistry(page: Page): Promise<Registry> {
  const registry: Registry = {
    workspaces: [{ id: 'ws-default', displayName: 'Default', sortOrder: 0, isDefault: true, color: null, createdAt: CREATED_AT }],
    projects: [fakeProject('PROJ-001', 'Existing Project', 'EXI', 'ws-default')],
    created: [],
  };
  const withProjects = () => registry.workspaces.map(workspace => ({
    ...workspace, projects: registry.projects.filter(item => item.workspaceId === workspace.id),
  }));

  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { projects: false });
  await page.route('**/api/v1/studio/board**', route => json(route, EMPTY_GROUPED));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route('**/api/environment**', route => json(route, {
    isDev: false, devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false },
  }));
  await page.route('**/api/cli/usage**', route => json(route, { at: CREATED_AT, sessions: [] }));
  await page.route('**/api/cli/quota**', route => json(route, { at: CREATED_AT, ttlSeconds: 600, snapshots: [] }));
  await page.route('**/hubs/v1/studio/negotiate**', route => json(route, {
    negotiateVersion: 1, connectionId: 'workspace-management', connectionToken: 'workspace-management',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/watch-paths**', route => json(route, registry.projects.map(item => ({
    name: item.displayName, path: item.storageLocation, rootPath: item.rootPath,
  }))));
  await page.route('**/api/cli/*/models*', route => json(route, { models: [], source: 'workspace-management-e2e' }));
  await page.route('**/api/projects/execution-capability', route => json(route, { localCodingAdmitted: true }));
  // Per-project reads the shell starts for every registered project.
  await page.route('**/api/projects/*/milestones*', route => json(route, {
    milestones: [], days: [], summary: { unreadCount: 0, openCourseCorrections: [], autonomyShare: null,
      teamMemberDecisions: 0, ownerDecisions: 0, codeChangeByArea: [] },
  }));
  await page.route('**/api/projects/*/goals', route => json(route, { projectName: '', folder: '', count: 0, items: [], invalid: [] }));
  await page.route('**/api/projects/*/deploy/lanes', route => json(route, { projectId: '', releaseDepth: 0, columns: [] }));
  await page.route('**/api/projects/settings*', route => json(route, {}));
  // Creating a project opens its setup, which reads its build and checkout state.
  await page.route('**/api/projects/*/build-profile', route => json(route, {
    profile: null, gateApplicable: false, verifyPlan: { source: 'none', commands: [] },
  }));
  await page.route('**/api/projects/*/execution', route => json(route, {
    valid: false, issues: [], source: 'integration-branch', repositoryDefinition: null, branch: 'main',
  }));
  await page.route('**/api/projects/*/pipeline-definition', route => json(route, { exists: false, valid: true, issues: [] }));
  await page.route('**/api/projects/*/execution/proposal-preview', route => json(route, {
    detectedStacks: [], reasoning: '', definition: '', prepareScript: '',
    reviewCommands: { build: [], test: [], lint: [] },
  }));
  await page.route('**/api/projects/*/checkout/status', route => json(route, {
    status: 'up-to-date', branch: 'main', behind: 0, dirtyFiles: [], lockFile: null,
  }));
  const batchSettings = {
    enabled: false, scope: 'code', planner: 'threshold', minimumSize: 2, maximumSize: 4,
    deadlineMinutes: 30, lookAheadMinutes: 15, urgentTags: [], riskPolicy: 'balanced',
    calibration: 'empirical', stacking: 'off', overlap: 'separate', reviewTestLevel: 'work-package',
    gateTimeoutMinutes: 90, preCheckEnabled: true, advisor: { mode: 'off', cliType: 'codex', timeoutSeconds: 45 },
  };
  const setupReads: [string, unknown][] = [
    ['**/api/projects/*/snapshot', { settings: { autoCommit: false, crashRecoveryEnabled: false, autoPushStrategy: 'never',
      runnerMode: null, orchestratorModel: null }, runnerStatus: null, orchestratorLogTail: [], orchestratorSession: null,
      paths: null, reviewDecisionsPending: [], runnerPendingDecisions: [], queueHealth: null }],
    ['**/api/projects/*/cli-modes', { resolved: {}, overrides: {}, available: ['yolo', 'workspace-write'] }],
    ['**/api/projects/*/cli-context-modes', { resolved: {}, overrides: {}, available: ['clean', 'shared'] }],
    ['**/api/projects/*/brief-check', { enabled: false, cliType: 'claude', model: '', thinkingLevel: '', configured: null }],
    ['**/api/projects/*/deploy/settings', { deployClass: 'K1', holdAutomatic: false, quickChanges: 'off', quickChangesNote: null, canEdit: true }],
    ['**/api/projects/*/acceptance-rail', { enabled: false, dailyCap: 10, canEdit: true }],
    ['**/api/projects/*/quality-studio', { connected: false, repositoryId: null, state: 'not-registered', reason: null }],
    ['**/api/integrations/quality-studio/status**', { state: 'not-connected', configured: false, owner: true, repositoryId: null }],
    ['**/api/projects/*/quota-wait-policy', { enabled: false, thresholdMinutes: 30, source: 'global', projectEnabled: null,
      projectThresholdMinutes: null, globalEnabled: false, globalThresholdMinutes: 30 }],
    ['**/api/projects/*/incident-webhook', { configured: false, destination: '' }],
    ['**/api/projects/*/batch-gate', { settings: batchSettings, limits: { hardMaximumSize: 8 } }],
    ['**/api/projects/*/batch-gate/state**', { plan: { decision: 'disabled', reason: 'Batch verification is disabled.',
      targetSize: 0, proposedMembers: [], upcoming: [] }, pending: [], batches: [], members: {} }],
    ['**/api/projects/*/autonomy', { level: 2 }],
    ['**/api/projects/*/server-checkout', { projectId: '', state: 'present', step: null, repositoryUrl: null,
      repositoryPath: '/work/billing', branch: 'main', error: null }],
  ];
  for (const [pattern, body] of setupReads) await page.route(pattern, route => json(route, body));
  await page.route(/\/api\/v1\/workspaces(\?.*)?$/, async route => {
    const request = route.request();
    if (request.method() === 'POST') {
      const body = request.postDataJSON() as { displayName: string; color?: string | null };
      const id = `ws-${body.displayName.toLowerCase().replace(/[^a-z0-9]+/g, '-')}`;
      registry.workspaces.push({ id, displayName: body.displayName, sortOrder: registry.workspaces.length,
        isDefault: false, color: body.color ?? null, createdAt: CREATED_AT });
      return json(route, { id, displayName: body.displayName }, 201);
    }
    return json(route, withProjects());
  });
  await page.route(/\/api\/workspaces\/ws-[^/]+$/, async route => {
    const request = route.request();
    if (request.method() !== 'PUT') return route.fallback();
    const id = decodeURIComponent(new URL(request.url()).pathname.split('/').pop() ?? '');
    const patch = request.postDataJSON() as { displayName?: string };
    const workspace = registry.workspaces.find(item => item.id === id);
    if (workspace && patch.displayName) workspace.displayName = patch.displayName;
    return json(route, workspace ?? {});
  });
  await page.route(/\/api\/v1\/projects(\?.*)?$/, async route => {
    const request = route.request();
    if (request.method() === 'POST') {
      const body = request.postDataJSON() as { workspaceId: string; displayName: string; shortCode: string };
      registry.created.push({ workspaceId: body.workspaceId });
      const created = fakeProject(`PROJ-00${registry.projects.length + 1}`, body.displayName, body.shortCode, body.workspaceId);
      registry.projects.push(created);
      return json(route, created, 201);
    }
    return json(route, registry.projects);
  });
  await page.route(/\/api\/projects\/PROJ-\d+$/, async route => {
    const request = route.request();
    const id = decodeURIComponent(new URL(request.url()).pathname.split('/').pop() ?? '');
    const project = registry.projects.find(item => item.id === id);
    if (request.method() === 'PUT') {
      const patch = request.postDataJSON() as { displayName?: string; workspaceId?: string };
      if (project) Object.assign(project, patch);
      return json(route, project ?? {});
    }
    if (request.method() === 'DELETE') {
      registry.projects = registry.projects.filter(item => item.id !== id);
      return json(route, { deletedId: id, displayName: project?.displayName, storageLocation: project?.storageLocation });
    }
    return route.fallback();
  });
  return registry;
}

/** Settings > Workspaces by its deep link; the other settings sections read APIs this fake leaves empty. */
async function openWorkspaces(page: Page): Promise<Locator> {
  await page.evaluate(() => { window.location.hash = '#/workspace/settings/workspaces'; });
  const management = page.getByTestId('workspace-management');
  await expect(management).toBeVisible({ timeout: 20_000 });
  return management;
}

function workspaceRow(management: Locator, name: string): Locator {
  return management.getByTestId('settings-workspace-row')
    .filter({ has: management.page().getByTestId('settings-workspace-rename').getByText(name, { exact: true }) });
}

function projectRow(scope: Locator, name: string): Locator {
  return scope.getByTestId('settings-project-row').filter({ hasText: name });
}

test('a person creates a workspace, adds, renames, moves and deletes a project in Settings', async ({ page }) => {
  test.setTimeout(120_000);
  const registry = await installRegistry(page);
  await page.goto('/', { waitUntil: 'domcontentloaded' });

  let management = await openWorkspaces(page);

  // Create a workspace.
  await management.getByTestId('settings-workspace-create').click();
  const createDialog = page.getByTestId('workspace-create-dialog');
  await expect(createDialog).toBeVisible();
  await page.getByTestId('workspace-create-name').fill('Delivery');
  await page.getByTestId('workspace-create-submit').click();
  await expect(createDialog).toBeHidden();
  await expect(workspaceRow(management, 'Delivery')).toBeVisible();

  // Rename it inline.
  await workspaceRow(management, 'Delivery').getByTestId('settings-workspace-rename').click();
  const renameInput = management.getByTestId('settings-workspace-rename-input');
  await renameInput.fill('Delivery Ops');
  await renameInput.press('Enter');
  await expect(workspaceRow(management, 'Delivery Ops')).toBeVisible();
  expect(registry.workspaces.map(item => item.displayName)).toContain('Delivery Ops');

  // Add a project to it from its own row.
  await workspaceRow(management, 'Delivery Ops').getByRole('button', { name: 'Add project to Delivery Ops' }).click();
  const onboard = page.getByTestId('onboard-project-dialog');
  await expect(onboard).toBeVisible();
  await onboard.getByTestId('onboard-project-display-name').fill('Billing');
  await onboard.getByTestId('onboard-project-short-code').fill('BIL');
  await onboard.getByTestId('onboard-project-submit').click();
  await onboard.getByTestId('onboard-project-open-settings').click();
  await expect(onboard).toBeHidden();
  expect(registry.created).toEqual([{ workspaceId: 'ws-delivery' }]);

  // Creating a project opens its setup; come back to Settings > Workspaces.
  management = await openWorkspaces(page);
  const delivery = workspaceRow(management, 'Delivery Ops');
  await expect(projectRow(delivery, 'Billing')).toBeVisible();

  // Rename the project.
  page.once('dialog', dialog => void dialog.accept('Billing Core'));
  await projectRow(delivery, 'Billing').getByTestId('settings-project-rename').click();
  await expect(projectRow(delivery, 'Billing Core')).toBeVisible();

  // Move it to the default workspace.
  await projectRow(delivery, 'Billing Core').getByTestId('settings-project-workspace').click();
  await page.getByTestId('settings-project-move-item-ws-default').click();
  const defaults = workspaceRow(management, 'Default');
  await expect(projectRow(defaults, 'Billing Core')).toBeVisible();
  await expect(projectRow(workspaceRow(management, 'Delivery Ops'), 'Billing Core')).toHaveCount(0);

  // Delete it through both confirmation stages.
  await projectRow(defaults, 'Billing Core').getByTestId('settings-project-delete').click();
  await page.locator('[role="alertdialog"]:visible').getByTestId('confirm-dialog-confirm').click();
  const typed = page.locator('[role="alertdialog"]:visible');
  await expect(typed.getByTestId('confirm-dialog-confirm')).toBeDisabled();
  await typed.getByTestId('confirm-dialog-typed-input').fill('Billing Core');
  await typed.getByTestId('confirm-dialog-confirm').click();
  await expect(projectRow(management, 'Billing Core')).toHaveCount(0);
  expect(registry.projects.map(item => item.displayName)).toEqual(['Existing Project']);
});

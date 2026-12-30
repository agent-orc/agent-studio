import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { dismissDevErrorDialog, setSettledTheme } from '../helpers/theme';
import { mockConnectedHub, stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * AGT-5675: a Ready card whose project no assigned live runner may work in
 * names runner and project. The Owner gets the way to the Projects section of
 * the runner's access page; everyone else reads who can change it. Fully
 * mocked; `RunnerBindingHoldEndpointsTests` covers the server side.
 */
const PROJECT = 'Schulatlas';
const WATCH_PATH = '/fixtures/schulatlas';
const NOW = '2026-12-29T09:00:00Z';
const RUNNER = { id: 'runner_hosting01coding', name: 'hosting-01-coding' };
const RESULTS = process.env['JOB_RESULTS_DIR'] ?? 'test-results';
const REASON = `${RUNNER.name} is not allowed to work in ${PROJECT}. The Owner can add the project on the runner's access page.`;

const CARD = {
  id: 'sch-1', key: 'SCH-1', displayKey: 'SCH-1', taskKey: `${WATCH_PATH}::sch-1`, title: 'Import the school list of Bavaria',
  state: '2-ready', order: 1, agent: 'claude', cliType: 'claude', createdAt: '2026-12-28T09:00:00Z', lastActivity: '2026-12-28T09:00:00Z',
  watchPath: WATCH_PATH, projectName: PROJECT, folderPath: `${WATCH_PATH}/2-ready/sch-1`, commits: [], tags: [],
  waitingReason: REASON, plainReason: REASON,
  pickupHold: {
    mechanism: 'runner-project-binding', classification: 'unsatisfiable', unsatisfiable: true, reason: REASON, sinceUtc: '2026-12-28T09:00:00Z',
    resolutions: [{
      kind: 'allow-runner-project', label: `Allow ${PROJECT} for ${RUNNER.name}`,
      detail: "Add the project in the Projects section of the runner's access page. A runner takes the card after that.",
      action: { kind: 'route', target: 'runner-access', project: PROJECT, hostId: RUNNER.id },
    }],
  },
  liveStatus: { attempt: 1, activeStep: null, nextSteps: [], queue: { kind: 'runner', position: 1, reasonCode: 'runner-project-binding', reason: REASON } },
};
const PROJECTS = [
  { id: 'PROJ-001', displayName: 'Website', shortCode: 'WEB', workspaceId: 'ws-default', storageLocation: '/fixtures/website', sortOrder: 0, archived: false, urls: [] },
  { id: 'PROJ-002', displayName: PROJECT, shortCode: 'SCH', workspaceId: 'ws-default', storageLocation: WATCH_PATH, sortOrder: 1, archived: false, urls: [] },
];

const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

/** The reads behind the opened card; everything the hold needs is on the card itself. */
function detailRead(name: string): unknown {
  const missing = { state: 'missing', originalBytes: 0 };
  if (name === 'core') return {
    ...CARD, projectId: 'PROJ-002', kind: 'task', taskType: 'chore', lane: CARD.state, mode: 'coding', state: 'ready', released: false,
    pendingIntent: false, enteredLaneAt: CARD.createdAt, coreVersion: '1', runtimeVersion: '1',
    pins: { modelExplicit: false, thinkingLevelExplicit: false, allowWebAccess: false, noBranchExpected: false },
    actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
    blocking: { dependencyBlocked: false, dependencyState: 'ready', dependencies: [], dependsOn: [], blockedBy: [] },
    runtime: { location: 'none', leaseState: 'none' }, statusSummary: missing,
    prompt: { state: 'ready', text: 'Import the list.', originalBytes: 16 }, timeline: { ...missing, events: [] },
  };
  if (name === 'session-events') return { events: [], sessionChain: [] };
  if (name === 'plan') return { hasPlan: false, source: null, snapshotCount: 0, activeItemId: null, items: [], unassignedSubActions: [] };
  if (name === 'pipeline') return {
    pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
    execution: null, executions: [], config: {}, cost: null,
  };
  if (name === 'runs' || name === 'run-facts') return {
    runCount: 0, firstStartedAt: null, lastActivityAt: null, hasActiveRun: false, runs: [], promptEntries: [], refinements: [], runnerEvents: [],
  };
  const resource = name.replace('details/', '');
  return {
    id: CARD.id, taskKey: CARD.taskKey, projectId: 'PROJ-002', attemptId: null, coreVersion: '1', resource, version: '1',
    computedAt: NOW, state: 'ready', reason: null,
    data: resource === 'overview' ? CARD : resource === 'documents' ? { name: 'prompt.md', markdown: 'Import the list.', summaryState: null }
      : resource === 'review' ? { reviewProjection: null, evidence: [] } : resource === 'skills' ? { receipts: [] } : {},
  };
}

let problems: string[] = [];
test.beforeEach(({ page }) => {
  problems = [];
  page.on('pageerror', error => problems.push(error.message));
  // The stub refuses the optional operator reads with 404, as a server without them does.
  page.on('console', message => {
    if (message.type() === 'error' && !/404 \(Not Found\)/.test(message.text())) problems.push(`${message.text()} ${message.location().url}`);
  });
});
test.afterEach(async ({ page }) => {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
  expect(problems).toEqual([]);
});

async function openBoard(page: Page, role: 'owner' | 'operator'): Promise<void> {
  const user = { id: 'usr_1', username: 'person', displayName: 'Person', role, projects: ['*'], disabled: false, mustChangePassword: false, hasFactor: true };
  const session = { profile: 'networked', bootstrapRequired: false, authenticated: true, user };
  await page.clock.setFixedTime(new Date(NOW));
  await page.addInitScript(() => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
    v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
  })));
  await page.route('**/api/**', route => json(route, []));
  await page.route(/\/api\/projects\/[^/]+\/milestones/, route => json(route, { milestones: [], days: [], summary: { codeChangeByArea: [] } }));
  await page.route(/\/api\/projects\/[^/]+\/workbenches/, route => json(route, { projectName: PROJECT, includesHistory: false, count: 0, items: [] }));
  await page.route('**/api/magazine/owner-notifications', route => json(route, { notices: [] }));
  await stubMockedStudioSession(page, { auth: false, projects: false });
  await page.route('**/api/auth/status', route => json(route, session));
  await page.route('**/api/v1/studio/auth/status', route => json(route, session));
  await page.route(/\/api\/(v1\/)?projects(\?|$)/, route => json(route, PROJECTS));
  await page.route('**/api/v1/workspaces**', route => json(route, [{ id: 'ws-default', displayName: 'Default', sortOrder: 0, isDefault: true, projects: PROJECTS }]));
  await page.route('**/api/watch-paths**', route => json(route, [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]));
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route(/\/api\/cli\/quota(\?|$)/, route => json(route, { clis: [], snapshots: [] }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, { projects: {} }));
  await page.route('**/healthz', route => json(route, { status: 'ok' }));
  await mockConnectedHub(page);
  await page.route(/\/tasks\/sch-1\/(core|details\/[^/?]+|run-facts|session-events|plan|pipeline|runs)(\?|$)/i,
    route => json(route, detailRead(new URL(route.request().url()).pathname.split(/\/sch-1\//i)[1])));
  await page.route(/\/api\/tasks(\?|$)/, route => json(route, [CARD]));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [CARD], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], review: [], humanReview: [], escalated: [], completed: [], archive: [],
  }));
  await page.route('**/api/auth/iam', route => json(route, {
    roles: [], permissions: [], iamVersion: 1, users: [user], groups: [], serviceAccounts: [], bindings: [], invitations: [],
  }));
  await page.route(/\/api\/auth\/(audit\/(backups|factors)|iam\/(operator-agents|operator-approvals|operator-confirmation-levels|operator-catalogue|standing-grants))/,
    route => json(route, { message: 'Not found' }, 404));
  await page.route('**/api/auth/confirming-devices', route => json(route, { devices: [], hasSecurityKey: false, requests: [] }));
  await page.route('**/api/auth/runners', route => json(route, [{
    ...RUNNER, createdAt: '2026-12-01T09:00:00Z', lastSeenAt: NOW, revokedAt: null, projects: ['PROJ-001'],
    credentials: [{ id: 'cred_1', scopes: ['runner.claim'], expiresAt: '2027-01-28T09:00:00Z' }],
  }]));
  await page.goto('/?includeFixtures=true', { waitUntil: 'domcontentloaded' });
  await expect(page.getByTestId('studio-board')).toBeVisible({ timeout: 15_000 });
  await dismissDevErrorDialog(page);
  // The header fills in after the board; the pictures wait for it.
  await expect(page.getByRole('button', { name: /Needs you/ }).first()).toBeVisible();
  await expect(page.getByPlaceholder('Filter key, title or model')).toBeVisible();
  // The mocked shell has no live hub.
  await page.addStyleTag({ content: 'app-error-dialog, app-offline-banner, [data-testid="error-dialog-overlay"] { display: none !important; }' });
}

async function shoot(page: Page, name: string): Promise<void> {
  for (const theme of ['light', 'dark'] as const) {
    const path = join(RESULTS, `${name}-${theme}.png`);
    mkdirSync(dirname(path), { recursive: true });
    await setSettledTheme(page, theme);
    await page.screenshot({ path });
  }
}

/** The whole sentence is readable: its end says who can change it. */
async function expectWholeReason(page: Page): Promise<void> {
  const reason = page.getByTestId('task-card-compact-reason').filter({ hasText: REASON });
  await expect(reason).toBeVisible();
  expect(await reason.evaluate(node => [node, ...node.querySelectorAll<HTMLElement>('*')].every(part => part.scrollWidth <= part.clientWidth + 1
    || getComputedStyle(part).overflowX === 'visible'))).toBe(true);
}

const card = (page: Page) => page.getByTestId('task-card').filter({ hasText: CARD.title });

for (const width of [1440, 390]) {
  test(`the Owner reads the reason on the card and opens the Projects section of that runner at ${width} px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await openBoard(page, 'owner');
    if (width === 390) await page.getByRole('combobox', { name: 'Board lane' }).selectOption('2-ready');

    await expectWholeReason(page);
    const link = card(page).getByTestId('runner-access-link');
    await expect(link).toHaveText(`Allow ${PROJECT} for ${RUNNER.name}`);
    expect(await card(page).evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    await shoot(page, `board/after-${width}`);

    // The keyboard reaches the link with a visible ring.
    await page.getByRole('button', { name: CARD.title }).or(card(page)).first().focus();
    await expect.poll(async () => {
      await page.keyboard.press('Tab');
      return link.evaluate(node => (node.contains(document.activeElement) || node.querySelector(':focus') !== null)
        && getComputedStyle(document.activeElement!).outlineStyle !== 'none');
    }, { intervals: [50] }).toBe(true);
    await expect(page.getByRole('tooltip')).toHaveText("Open the Projects section of the runner's access page");
    await shoot(page, `board/link-focus-${width}`);
    await page.keyboard.press('Escape');
    await expect(page.getByRole('tooltip')).toHaveCount(0);
    await expect(link).toBeFocused();
    await expectWholeReason(page);

    await link.click();
    await expect(page).toHaveURL(/#\/users\?runner=runner_hosting01coding$/);
    const section = page.getByTestId('access-detail-panel').locator('#access-runner-projects');
    await expect(section).toBeInViewport();
    await expect(section).toContainText('Website');
    // The page behind the detail area stays at its top.
    if (width === 1440) await expect(page.getByTestId('access-area').getByRole('heading', { name: 'Access', exact: true })).toBeInViewport();
    await expect(page.locator('#access-runner-projects-title')).toBeFocused();
    await expect(page.getByTestId(`access-runner-edit-projects-${RUNNER.id}`)).toBeVisible();
    await shoot(page, `access/runner-projects-${width}`);
  });
}

test('a person without the Owner right reads who can change it and is offered no action', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await openBoard(page, 'operator');

  await expectWholeReason(page);
  await expect(card(page).getByTestId('runner-access-link')).toHaveCount(0);
  await shoot(page, 'board-without-owner-right/after-1440');
});

for (const width of [1440, 390]) {
  test(`the opened card offers the way out to the Owner at ${width} px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await openBoard(page, 'owner');
    if (width === 390) await page.getByRole('combobox', { name: 'Board lane' }).selectOption('2-ready');
    await card(page).getByText(CARD.title).click();

    const hold = page.getByTestId('pickup-hold').first();
    await expect(hold.getByTestId('pickup-hold-reason')).toHaveText(REASON);
    const way = hold.getByTestId('pickup-hold-link-allow-runner-project');
    await expect(way).toContainText('Open runner access');
    expect(await hold.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    await shoot(page, `detail/after-${width}`);
    await way.click();
    await expect(page.locator('#access-runner-projects-title')).toBeFocused();
  });
}

test('the opened card gives a person without the Owner right the reason alone', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await openBoard(page, 'operator');
  await card(page).getByText(CARD.title).click();

  const hold = page.getByTestId('pickup-hold').first();
  await expect(hold.getByTestId('pickup-hold-reason')).toHaveText(REASON);
  await expect(hold.getByTestId('pickup-hold-ways-out')).toHaveCount(0);
  await shoot(page, 'detail-without-owner-right/after-1440');
});

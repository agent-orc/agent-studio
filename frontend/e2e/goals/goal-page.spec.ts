import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { exampleCostAccount, exampleGoal, exampleJournal, exampleStatus } from '../../src/app/features/goals/testing/goal-page.fixture';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { setTheme } from '../helpers/theme';

// AGT-5288: the goal page U1 (header) and U2 (milestone timeline), and Goals in the Work group (U9).
// AGT-5290: U5 (journal with paging and kind filter), U6 (team) and U7 (costs).
const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results/goals';
test.use({ reducedMotion: 'reduce' });
const stamp = '2027-01-20T08:00:00Z';
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'MEMO',
  workspaceId: 'ws-goals', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-goals', displayName: 'Goals workspace', sortOrder: 0, isDefault: true, color: null,
  createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const goal = exampleGoal();
const goalUrl = `/api/projects/${project.id}/goals/${goal.key}`;

const costUrl = `/api/workspaces/${workspace.id}/projects/${project.id}/quota/goals/${goal.key}`;
const journalFirst = exampleJournal(50);
const journalOlder = exampleJournal(4, undefined, 50);
const journalCursor = `${journalFirst[49].at}|${journalFirst[49].id}`;

interface MockOptions { moves?: unknown[]; costAccount?: boolean; journalBefore?: (string | null)[] }

async function mockStudio(page: Page, role: 'owner' | 'operator', options: MockOptions = {}) {
  const { moves = [], costAccount = true, journalBefore = [] } = options;
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'goal-mock', connectionToken: 'goal-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  let current = goal;
  await page.route('**/api/**', route => {
    const url = new URL(route.request().url());
    const path = decodeURIComponent(url.pathname);
    const json = (payload: unknown) => route.fulfill({ json: payload });
    if (path === '/api/v1/studio/auth/status' || path === '/api/auth/status') return json({
      profile: 'local', bootstrapRequired: false, authenticated: true, user: { id: role, role, displayName: `Studio ${role}` } });
    if (path === '/api/operator/attention') return json({ items: [], count: 0 });
    if (path.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    if (path === `/api/workspaces/${workspace.id}/team-members`) return json({ teamMembers: [] });
    if (path === '/api/usage/cockpit') return json({ workspaceId: workspace.id, clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at: stamp, sessions: [] });
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path.endsWith('/cli/quota')) return json({ at: stamp, ttlSeconds: 600, snapshots: [] });
    if (path.endsWith('/quota/admission')) return json({ workspaceId: workspace.id, projects: [],
      workspace: { status: 'ok', reason: null, overrideActive: false, codingAllowed: true, hostingAllowed: true } });
    if (path === '/api/v1/workspaces' || path === '/api/workspaces') return json([workspace]);
    if (path === '/api/v1/projects') return json([project]);
    if (path === `/api/projects/${project.id}/goals`) return json({ projectName: project.id, folder: 'goals', count: 1, items: [current], invalid: [] });
    if (path === goalUrl) return json(current);
    if (path === `${goalUrl}/status`) return json(current.state === 'paused'
      ? exampleStatus({ state: 'paused', continuesWhen: 'The Owner resumes the goal.' }) : exampleStatus());
    if (path === `${goalUrl}/journal`) {
      const before = url.searchParams.get('before');
      journalBefore.push(before);
      return json(before === journalCursor ? { entries: journalOlder, nextBefore: null } : { entries: journalFirst, nextBefore: journalCursor });
    }
    if (path === costUrl) return costAccount ? json(exampleCostAccount())
      : route.fulfill({ status: 404, json: { error: `Goal ${goal.key} has no cost account.` } });
    if (path === `${goalUrl}/move`) {
      const body = route.request().postDataJSON();
      moves.push(body);
      current = { ...current, state: body.to, pausedUntil: body.pausedUntil ?? null, revision: 'r8' };
      return json({ success: true, errorCode: null, error: null, goal: current });
    }
    if (path === `/api/projects/${project.id}/focus-graph`) return json({ project: project.displayName, focus: `goal:${goal.key}`,
      budget: 120, budgetExceeded: false, hasRelations: false, facets: { kinds: [], areas: [], states: [], owners: [] },
      metric: { name: 'none', fromMs: null, untilMs: null }, nodes: [], edges: [] });
    if (path.endsWith('/board')) return json({ backlog: [], preparation: [], orchestratorPrep: [], ready: [],
      progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [],
      escalated: [], completed: [], archive: [], gitStateAt: null, stale: false });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    return json(path.endsWith('/budget') ? {} : []);
  });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`goal page shows the header and milestone timeline on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await mockStudio(page, 'owner');

    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('goal-page');
    await expect(view.getByTestId('goal-page-title')).toHaveText('MemoWikis migration');
    await expect(view.getByTestId('goal-page-lifecycle')).toContainText('Active');
    await expect(view.getByTestId('goal-page-state')).toContainText('At risk');
    await expect(view.getByTestId('goal-page-continues')).toHaveText('M2 is moved, or MEMO-42 and MEMO-44 are accepted.');
    await expect(view.getByTestId('goal-page-owner')).toHaveText('Ada Owner');
    await expect(view.getByTestId('goal-page-pause-toggle')).toBeVisible();
    await expect(view.locator('[data-testid^="goal-milestone-toggle-"]')).toHaveCount(3);

    const moved = view.getByTestId('goal-milestone-toggle-M2');
    await moved.click();
    await expect(moved).toHaveAttribute('aria-expanded', 'true');
    await expect(view.getByTestId('goal-milestone-moves-M2')).toContainText('Reason: Backup target not reachable.');
    if (device === 'desktop') {
      // Goals lives in the Work group (U9) and stays the active item on a goal page.
      const goalsItem = page.getByTestId('studio-nav-goals');
      await expect(goalsItem).toHaveAttribute('aria-current', 'page');
      await expect(page.getByTestId('studio-nav-group-work').getByTestId('studio-nav-goals')).toHaveCount(1);
    }

    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(view.getByTestId('goal-milestone-detail-M2')).toBeVisible();
      await page.screenshot({ animations: 'disabled', fullPage: true, path: join(resultDir, `goal-page-${device}-${theme}.png`) });
    }
    expect(pageErrors).toEqual([]);
  });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`goal page shows the journal, team and costs on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    const journalBefore: (string | null)[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await mockStudio(page, 'owner', { journalBefore });

    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('goal-page');
    const journal = view.getByTestId('goal-journal');
    const entries = journal.locator('[data-testid^="goal-journal-entry-"]');
    await expect(entries).toHaveCount(50);
    await journal.getByTestId('goal-journal-older').click();
    await expect(entries).toHaveCount(54);
    await expect(journal.getByTestId('goal-journal-end')).toBeVisible();
    expect(journalBefore).toEqual([null, journalCursor]);

    await journal.getByTestId('goal-journal-filter-reports').click();
    await expect(entries).toHaveCount(11);
    await expect(journal.locator('[data-testid^="goal-journal-entry-"]:not([data-kind="team-lead-report"])')).toHaveCount(0);

    const team = view.getByTestId('goal-team');
    await expect(team.getByTestId('goal-team-owner')).toHaveText('Ada Owner');
    await expect(team.getByTestId('goal-team-mode')).toContainText('Shadow');
    await expect(team.getByTestId('goal-team-cadence')).toHaveText('daily 08:00 and on goal events');

    const costs = view.getByTestId('goal-costs');
    await expect(costs.getByTestId('goal-costs-spent')).toHaveText('At least 42.35 USD');
    await expect(costs.getByTestId('goal-costs-budget')).toHaveText('No budget set');
    await expect(costs.getByTestId('goal-costs-unpriced')).toContainText('3 entries have no price');

    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await team.scrollIntoViewIfNeeded();
      await page.screenshot({ animations: 'disabled', fullPage: true, path: join(resultDir, `goal-page-u5-u7-${device}-${theme}.png`) });
      if (device === 'phone') {
        await journal.getByTestId('goal-journal-filter-all').scrollIntoViewIfNeeded();
        await page.screenshot({ animations: 'disabled', path: join(resultDir, `goal-page-u5-journal-${device}-${theme}.png`) });
      }
    }
    expect(pageErrors).toEqual([]);
  });
}

test('the costs area says the cost account is not available yet on 404', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  await mockStudio(page, 'owner', { costAccount: false });
  await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
  const costs = page.getByTestId('goal-costs');
  await expect(costs.getByTestId('goal-costs-unavailable')).toHaveText('Cost account not available yet');
  await expect(costs.getByTestId('goal-costs-spent')).toHaveCount(0);
  mkdirSync(resultDir, { recursive: true });
  await costs.screenshot({ animations: 'disabled', path: join(resultDir, 'goal-page-costs-not-available-desktop-light.png') });
  expect(pageErrors).toEqual([]);
});

test('the Owner pauses a goal with a reason and resume date', async ({ page }) => {
  const moves: unknown[] = [];
  await mockStudio(page, 'owner', { moves });
  await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
  const view = page.getByTestId('goal-page');
  await view.getByTestId('goal-page-pause-toggle').click();
  await view.getByTestId('goal-page-move-reason').fill('Hosting budget is spent this month.');
  await view.getByTestId('goal-page-move-until').fill('2099-02-01');
  await view.getByTestId('goal-page-move-submit').click();
  await expect(view.getByTestId('goal-page-lifecycle')).toContainText('Paused');
  await expect(view.getByTestId('goal-page-resume-toggle')).toBeVisible();
  expect(moves).toEqual([{ to: 'paused', reason: 'Hosting budget is spent this month.', pausedUntil: '2099-02-01', expectedRevision: 'r7' }]);
});

test('an operator sees no Pause and reaches the page from the Goals list', async ({ page }) => {
  await mockStudio(page, 'operator');
  await page.goto(`/#/workspace/team/goals:${project.id}`, { waitUntil: 'domcontentloaded' });
  await page.getByTestId(`goal-page-link-${goal.key}`).click();
  await expect(page).toHaveURL(new RegExp(`#/goals/${project.id}/${goal.key}$`));
  const view = page.getByTestId('goal-page');
  await expect(view.getByTestId('goal-page-title')).toHaveText('MemoWikis migration');
  await expect(view.getByTestId('goal-page-pause')).toHaveCount(0);
});

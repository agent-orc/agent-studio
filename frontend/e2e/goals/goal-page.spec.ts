import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { exampleBoard, exampleDecisions, exampleGoal, exampleStatus } from '../../src/app/features/goals/testing/goal-page.fixture';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { setTheme } from '../helpers/theme';

// AGT-5288: the goal page U1 (header) and U2 (milestone timeline), and Goals in the Work group (U9).
// AGT-5289: U3 (cards by milestone) and U4 (problems and decisions, hard-limit escalations first).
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
const problems = [
  { kind: 'escalated', ref: 'MEMO-42', title: 'Verify the backup restore on Stage', since: '2027-01-19T06:00:00Z', onIt: 'hosting-lead' },
  { kind: 'milestone-overdue', ref: 'M3', title: 'Production switch-over', since: '2027-01-19T00:00:00Z', onIt: 'hosting-lead' },
];

async function mockStudio(page: Page, role: 'owner' | 'operator', moves: unknown[] = []) {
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
      ? exampleStatus({ state: 'paused', continuesWhen: 'The Owner resumes the goal.', problems }) : exampleStatus({ problems }));
    if (path === `${goalUrl}/decisions`) return json(exampleDecisions());
    if (path === `${goalUrl}/move`) {
      const body = route.request().postDataJSON();
      moves.push(body);
      current = { ...current, state: body.to, pausedUntil: body.pausedUntil ?? null, revision: 'r8' };
      return json({ success: true, errorCode: null, error: null, goal: current });
    }
    if (path === `/api/projects/${project.id}/focus-graph`) return json({ project: project.displayName, focus: `goal:${goal.key}`,
      budget: 120, budgetExceeded: false, hasRelations: false, facets: { kinds: [], areas: [], states: [], owners: [] },
      metric: { name: 'none', fromMs: null, untilMs: null }, nodes: [], edges: [] });
    if (path.endsWith('/board')) return json({ ...exampleBoard(), gitStateAt: null, stale: false });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    return json(path.endsWith('/budget') ? {} : []);
  });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`goal page shows the header, milestones, cards and problems on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    // The fixture dates lie in January 2027; times in lane read from this clock.
    await page.clock.setFixedTime(new Date(stamp));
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

    const cards = view.getByTestId('goal-cards');
    await expect(cards.locator('[data-testid^="goal-cards-group-"]')).toHaveCount(4);
    await expect(cards.getByTestId('goal-cards-group-M2').locator('[data-testid^="goal-card-"]')).toHaveCount(2);
    await expect(cards.getByTestId('goal-cards-group-none')).toContainText('MEMO-39');
    await expect(cards.getByTestId('goal-card-MEMO-50')).toHaveCount(0);
    const u4 = view.getByTestId('goal-problems');
    await expect(u4.locator('[data-testid^="goal-escalation-DEC"], [data-testid^="goal-problem-"], [data-testid^="goal-decision-"]').first())
      .toHaveAttribute('data-testid', 'goal-escalation-DEC-MEMO-8');
    await expect(u4.getByTestId('goal-escalation-recommended-DEC-MEMO-8')).toContainText('Recommended: Hold the hard limit.');
    await expect(u4.getByTestId('goal-escalation-open-DEC-MEMO-8')).toHaveAttribute('href', '#/decisions/DEC-MEMO-8');
    await expect(u4.getByTestId('goal-problem-escalated-MEMO-42')).toContainText('on it: Hosting lead');
    if (device === 'phone') {
      // On a phone U4 follows the header, so an owner escalation stands before the timeline.
      const u4Top = (await u4.boundingBox())!.y;
      expect(u4Top).toBeLessThan((await view.getByTestId('goal-milestones').boundingBox())!.y);
    }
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
      // The page scrolls inside the shell, so U3 and U4 get their own capture.
      await view.getByTestId(device === 'phone' ? 'goal-cards' : 'goal-problems').scrollIntoViewIfNeeded();
      await page.screenshot({ animations: 'disabled', path: join(resultDir, `goal-page-u3-u4-${device}-${theme}.png`) });
      await view.getByTestId('goal-page-header').scrollIntoViewIfNeeded();
    }
    expect(pageErrors).toEqual([]);
  });
}

test('the Owner pauses a goal with a reason and resume date', async ({ page }) => {
  const moves: unknown[] = [];
  await mockStudio(page, 'owner', moves);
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

test('a card row opens the card', async ({ page }) => {
  await mockStudio(page, 'owner');
  await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
  const row = page.getByTestId('goal-card-MEMO-44');
  await expect(row).toHaveAttribute('href', '#/tasks/MEMO-44');
  await row.click();
  await expect(page).toHaveURL(/#\/tasks\/MEMO-44/);
});

test('the Goals page selection panel shows the open hard-limit escalation', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockStudio(page, 'owner');
  await page.goto(`/#/workspace/team/goals:${project.id}`, { waitUntil: 'domcontentloaded' });
  const escalations = page.locator('#goal-detail').getByTestId('goal-escalations');
  await expect(escalations.getByTestId('goal-escalation-DEC-MEMO-8')).toContainText('Skip the restore drill to meet M2?');
  await expect(escalations.getByTestId('goal-escalation-recommended-DEC-MEMO-8')).toContainText('Hold the hard limit');
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ animations: 'disabled', path: join(resultDir, `goals-list-escalation-${theme}.png`) });
  }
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

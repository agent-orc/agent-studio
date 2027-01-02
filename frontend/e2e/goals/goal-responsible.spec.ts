import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { exampleBoard, exampleDecisions, exampleGoal, exampleStatus, exampleTeam } from '../../src/app/features/goals/testing/goal-page.fixture';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import type { GoalView } from '../../src/app/models/project-goals.model';
import { chooseFullStudio } from '../helpers/mobile-phone';
import { setTheme } from '../helpers/theme';

// AGT-5559: every goal names one responsible member, a goal without one warns, stands first in
// its group and cannot start, and the Owner chooses a member beside the warning.
const resultDir = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'goal-responsible');
const stamp = '2027-01-20T08:00:00Z';
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'MEMO',
  workspaceId: 'ws-goals', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-goals', displayName: 'Goals workspace', sortOrder: 0, isDefault: true, color: null,
  createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const quinn = { handle: '@quinn', name: 'Quinn', role: 'quality-lead', filled: true, instanceId: 'prs_quinn' };
const VIEWPORTS = { 1440: { width: 1440, height: 900 }, 390: { width: 390, height: 844 } } as const;

const initialGoals = (): GoalView[] => [
  exampleGoal(),
  exampleGoal({ key: 'MEMO-G11', title: 'The first customers use the new pages', targetDate: '2027-02-10', responsible: quinn, owner: '@quinn', documents: [] }),
  exampleGoal({ key: 'MEMO-G12', title: 'Hosting costs drop by a third', state: 'proposed', targetDate: '2027-04-30', owner: 'cost-controller',
    team: null, teamLeadRole: null, teamLeadInstance: null, humanOwner: null, documents: [], contributors: [], contributorNames: [],
    responsible: { role: 'cost-controller', filled: false } }),
  exampleGoal({ key: 'MEMO-G1', type: 'guardrail', title: 'Every wiki can be restored', state: 'defined', health: null, targetDate: null, rank: 1, documents: [] }),
  exampleGoal({ key: 'MEMO-G2', type: 'guardrail', title: 'The pages open within two seconds', state: 'defined', health: null, targetDate: null, rank: 2,
    owner: 'reliability-engineer', documents: [], responsible: { role: 'reliability-engineer', filled: false } }),
];

interface Backend { goals: GoalView[]; writes: { path: string; body: unknown }[]; errors: string[]; stale: boolean }

async function mockStudio(page: Page, role: 'owner' | 'operator' = 'owner'): Promise<Backend> {
  const backend: Backend = { goals: initialGoals(), writes: [], errors: [], stale: false };
  page.on('pageerror', error => backend.errors.push(error.message));
  page.on('console', message => {
    // The browser itself logs the 409 answers these tests ask for.
    // A role without a portrait shows a letter.
    const portrait = message.location().url.includes('/assets/portraits/');
    if (message.type() === 'error' && !portrait && !message.text().includes('status of 409')) backend.errors.push(message.text());
  });
  await page.clock.setFixedTime(new Date(stamp));
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'goal-mock', connectionToken: 'goal-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/healthz', route => route.fulfill({ status: 200, body: 'Healthy' }));
  await page.route('**/api/**', route => {
    const url = new URL(route.request().url());
    const path = decodeURIComponent(url.pathname);
    const json = (payload: unknown, status = 200) => route.fulfill({ status, json: payload });
    const written = (goal: GoalView) => {
      backend.goals = backend.goals.map(item => item.key === goal.key ? goal : item);
      return json({ success: true, errorCode: null, error: null, goal });
    };
    if (path === '/api/v1/studio/auth/status' || path === '/api/auth/status') return json({
      profile: 'local', bootstrapRequired: false, authenticated: true, user: { id: role, role, displayName: `Studio ${role}` } });
    if (path === `/api/workspaces/${workspace.id}/team-members/brief`) return json({ goals: [], members: [], activity: [],
      team: { state: 'working', permission: 'valid', canRenew: role === 'owner', members: 4, workingMembers: 4 } });
    const brief = path.match(/\/team-members\/brief\/goals\/PROJ-002\/([^/]+)$/);
    if (brief) {
      const goal = backend.goals.find(item => item.key === brief[1])!;
      return json({ goal: { project: project.id, projectName: project.displayName, key: goal.key, title: goal.title, kind: 'goal', state: goal.state === 'active' ? 'running' : goal.state },
        responsible: goal.responsible, steps: [{ title: 'The new contract is signed', due: '2027-02-15', state: 'planned' }], journal: [], documents: [] });
    }
    const goalPath = path.match(/^\/api\/projects\/PROJ-002\/goals\/(MEMO-G\d+)(?:\/([a-z]+))?$/);
    if (goalPath) {
      const [, key, part] = goalPath;
      const goal = backend.goals.find(item => item.key === key)!;
      if (route.request().method() === 'PUT') {
        const body = route.request().postDataJSON();
        backend.writes.push({ path, body });
        if (backend.stale) {
          backend.stale = false;
          backend.goals = backend.goals.map(item => item === goal ? { ...goal, revision: 'r8' } : item);
          return json({ success: false, errorCode: 'stale-revision', error: `${key} changed.`, goal: null }, 409);
        }
        return written({ ...goal, owner: body.owner, responsible: quinn, revision: 'r9' });
      }
      if (part === 'move') {
        backend.writes.push({ path, body: route.request().postDataJSON() });
        return goal.responsible.filled ? written({ ...goal, state: 'active', revision: 'r10' })
          : json({ success: false, errorCode: 'responsible-missing', error: `No one is responsible for ${key}. Choose a member, then start the goal.`, goal: null }, 409);
      }
      if (part === 'status') return json(exampleStatus(goal.state === 'active' ? {} : { state: null, continuesWhen: null }));
      if (part === 'decisions') return json(exampleDecisions().slice(0, 1));
      if (part === 'journal') return json({ entries: [], nextBefore: null });
      return json(goal);
    }
    if (path === '/api/projects/PROJ-002/team/load') return json(exampleTeam());
    if (path === '/api/projects/PROJ-002/goals') return json({ projectName: project.id, folder: 'goals', count: backend.goals.length, items: backend.goals, invalid: [] });
    if (path === '/api/projects/PROJ-002/focus-graph') {
      const focus = url.searchParams.get('focus') ?? '';
      return json({ project: project.displayName, focus, budget: 120, budgetExceeded: false, hasRelations: false,
        facets: { kinds: [], areas: [], states: [], owners: [] }, metric: { name: 'none', fromMs: null, untilMs: null }, nodes: [], edges: [] });
    }
    if (path === '/api/operator/attention/brief') return json({ counts: {}, items: [], unread: 0 });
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
    if (path.endsWith('/board')) return json({ ...exampleBoard(), gitStateAt: null, stale: false });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    return json(path.endsWith('/budget') ? {} : []);
  });
  return backend;
}

/** Neither the document nor the surface nor a container inside it may scroll sideways. */
async function expectNoSidewaysScroll(page: Page, surface: Locator): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
  expect(await surface.evaluate(element => [element, ...element.querySelectorAll('*')]
    .filter(node => ['auto', 'scroll'].includes(getComputedStyle(node).overflowX) && node.scrollWidth > node.clientWidth + 1)
    .map(node => `${node.tagName}.${node.className}`))).toEqual([]);
}

async function capture(page: Page, surface: Locator, name: string, width: string, focus?: Locator): Promise<void> {
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await focus?.scrollIntoViewIfNeeded();
    await expectNoSidewaysScroll(page, surface);
    await page.screenshot({ animations: 'disabled', path: join(resultDir, `${name}-${width}-${theme}.png`) });
  }
}

async function choose(area: Locator, handle: string): Promise<void> {
  await area.getByTestId('goal-choose-toggle').click();
  await area.getByTestId('goal-choose-member').selectOption(handle);
  await area.getByTestId('goal-choose-save').click();
}

for (const [width, viewport] of Object.entries(VIEWPORTS)) {
  test.describe(`${width} px`, () => {
    test.use({ viewport, reducedMotion: 'reduce', ...(width === '390' ? { hasTouch: true, isMobile: true } : {}) });

    test('the list names the responsible member and puts goals without one first', async ({ page }) => {
      const backend = await mockStudio(page);
      await chooseFullStudio(page);
      await page.goto('/#/workspace/team/goals:PROJ-002', { waitUntil: 'domcontentloaded' });
      const list = page.getByTestId('goals-page');
      const rows = list.locator('tbody tr');
      await expect(rows.locator('.goals__key')).toHaveText(['MEMO-G2', 'MEMO-G1', 'MEMO-G12', 'MEMO-G10', 'MEMO-G11']);
      await expect(rows.nth(0).getByTestId('goal-responsible-missing')).toHaveAttribute('data-tone', 'warning');
      await expect(rows.nth(1).getByTestId('goal-responsible-name')).toHaveText('Harper');
      await expect(rows.nth(1).getByTestId('participant-avatar')).toBeVisible();
      await capture(page, list, 'list', width, rows.nth(0));

      backend.stale = true;
      await choose(rows.nth(0), '@quinn');
      await expect(rows.nth(0).getByTestId('goal-choose-error')).toContainText('Load it again');
      await expect(rows.nth(0).getByTestId('goal-choose-member')).toHaveValue('@quinn');
      await capture(page, list, 'list-choose-stale', width, rows.nth(0));
      await rows.nth(0).getByTestId('goal-choose-reload').click();
      await rows.nth(0).getByTestId('goal-choose-save').click();
      await expect(rows.locator('.goals__key')).toHaveText(['MEMO-G1', 'MEMO-G2', 'MEMO-G12', 'MEMO-G10', 'MEMO-G11']);
      await expect(rows.nth(1).getByTestId('goal-responsible-name')).toHaveText('Quinn');
      // The goal moved down the list; the details stay on it.
      await expect(list.locator('#goal-detail')).toContainText('MEMO-G2');
      expect(backend.writes.map(write => write.body)).toEqual([
        { owner: '@quinn', expectedRevision: 'r7' }, { owner: '@quinn', expectedRevision: 'r8' }]);
      expect(backend.errors).toEqual([]);
    });

    test('the goal page refuses a start without a member and starts after the choice', async ({ page }) => {
      const backend = await mockStudio(page);
      await chooseFullStudio(page);
      await page.goto('/#/goals/PROJ-002/MEMO-G10', { waitUntil: 'domcontentloaded' });
      const view = page.getByTestId('goal-page');
      await expect(view.getByTestId('goal-page-responsible')).toContainText('Harper');
      await expect(view.getByTestId('goal-page-decides')).toHaveText('Ada Owner');
      await capture(page, view, 'page-filled', width, view.getByTestId('goal-page-title'));

      await page.goto('/#/goals/PROJ-002/MEMO-G12', { waitUntil: 'domcontentloaded' });
      const responsible = view.getByTestId('goal-page-responsible');
      await expect(responsible).toContainText('No one is responsible');
      await expect(responsible).toContainText('Role Cost controller');
      const start = view.getByTestId('goal-page-start');
      await start.getByTestId('goal-page-start-toggle').click();
      await start.getByTestId('goal-page-move-reason').fill('The budget is agreed.');
      await start.getByTestId('goal-page-move-submit').click();
      await expect(start.getByTestId('goal-page-move-error')).toContainText('No one is responsible for MEMO-G12.');
      await start.getByTestId('goal-choose-toggle').click();
      await start.getByTestId('goal-choose-member').selectOption('@quinn');
      await capture(page, view, 'page-start-refused', width, view.getByTestId('goal-page-title'));
      await start.getByTestId('goal-choose-save').click();
      await expect(responsible.getByTestId('goal-responsible-name')).toHaveText('Quinn');
      await expect(start.getByTestId('goal-page-move-reason')).toHaveValue('The budget is agreed.');
      await start.getByTestId('goal-page-move-submit').click();
      await expect(view.getByTestId('goal-page-lifecycle')).toContainText('Active');
      expect(backend.writes.map(write => write.body)).toEqual([
        { to: 'active', reason: 'The budget is agreed.', expectedRevision: 'r7' },
        { owner: '@quinn', expectedRevision: 'r7' },
        { to: 'active', reason: 'The budget is agreed.', expectedRevision: 'r9' }]);
      expect(backend.errors).toEqual([]);
    });

    test('the workspace Goals page names the member and offers Choose in the inspector', async ({ page }) => {
      const backend = await mockStudio(page);
      await chooseFullStudio(page);
      await page.goto('/#/workspace/team/goals', { waitUntil: 'domcontentloaded' });
      const view = page.getByTestId('workspace-goals');
      const rows = view.getByTestId('workspace-goal-row');
      await expect(rows).toHaveCount(5);
      await expect(rows.nth(0).getByTestId('goal-responsible-missing')).toHaveAttribute('data-tone', 'warning');
      await expect(rows.nth(1).getByTestId('goal-responsible-name')).toHaveText('Harper');
      const inspector = view.getByTestId('workspace-goal-inspector');
      await expect(inspector).toContainText('MEMO-G2');
      await capture(page, view, 'workspace', width);
      await choose(inspector, '@quinn');
      await expect(inspector.getByTestId('goal-responsible-name')).toHaveText('Quinn');
      await expect(view.getByTestId('goal-responsible-missing')).toHaveCount(1);
      expect(backend.writes.map(write => write.body)).toEqual([{ owner: '@quinn', expectedRevision: 'r7' }]);
      expect(backend.errors).toEqual([]);
    });

    test('the phone page names the member, and the Owner chooses one there', async ({ page }) => {
      const backend = await mockStudio(page);
      await page.goto('/#/m/team/goal/PROJ-002/MEMO-G10', { waitUntil: 'domcontentloaded' });
      const root = page.getByTestId('mobile-root');
      const card = page.getByTestId('team-goal-responsible');
      await expect(card).toContainText('Responsible');
      await expect(card.getByTestId('goal-responsible-name')).toHaveText('Harper');
      await capture(page, root, 'phone-filled', width);
      await page.goto('/#/m/team/goal/PROJ-002/MEMO-G12', { waitUntil: 'domcontentloaded' });
      await expect(card.getByTestId('goal-responsible-missing')).toContainText('No one is responsible');
      await capture(page, root, 'phone-unfilled', width);
      await card.getByTestId('goal-choose-toggle').click();
      await card.getByTestId('goal-choose-member').selectOption('@quinn');
      await capture(page, root, 'phone-choose', width);
      await card.getByTestId('goal-choose-save').click();
      await expect(card.getByTestId('goal-responsible-name')).toHaveText('Quinn');
      expect(backend.writes.map(write => write.body)).toEqual([{ owner: '@quinn', expectedRevision: 'r7' }]);
      expect(backend.errors).toEqual([]);
    });
  });
}

test('an operator sees the warning without Choose', async ({ page }) => {
  await mockStudio(page, 'operator');
  await page.goto('/#/workspace/team/goals:PROJ-002', { waitUntil: 'domcontentloaded' });
  await expect(page.getByTestId('goals-page').getByTestId('goal-responsible-missing').first()).toBeVisible();
  await expect(page.getByTestId('goal-choose')).toHaveCount(0);
});

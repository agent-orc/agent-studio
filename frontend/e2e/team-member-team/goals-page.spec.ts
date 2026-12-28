import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { GraphNeighbourhood, GraphNode } from '../../src/app/features/focus-graph/focus-graph.model';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { setTheme } from '../helpers/theme';

// Goals in the Team view, including Owner review of team member drafts.
const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results/team-member-team';
test.use({ reducedMotion: 'reduce' });
const stamp = '2026-12-01T09:00:00Z';
// AGT-4983: goal files live in the Studio data repository; a revision is the file's last data commit.
const dataGoals = 'workspaces/ws-goals/projects/PROJ-002/goals';
const fileVersion = '4b825dc642cb6eb9a060e54bf8d69288fbee4904';
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'AGT',
  workspaceId: 'ws-goals', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-goals', displayName: 'Goals workspace', sortOrder: 0, isDefault: true, color: null,
  createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const seeded = { at: stamp, actor: 'Operator', reason: 'Seeded from the goal concept.', from: null, to: 'defined' };
const guardrails = [
  ['The software is secure', 'security-officer', ['operations-warden', 'quality-lead'], true],
  ['The installation is recoverable', 'operations-warden', ['reliability-engineer'], true],
  ['Work flows', 'reliability-engineer', ['chief-of-staff'], false],
  ['Cost stays in budget', 'cost-controller', ['budget-steward', 'operations-warden'], false],
  ['Delivery is good', 'quality-lead', ['reliability-engineer'], false],
  ['The Studio is fast', 'reliability-engineer', ['design-lead'], false],
  ['The UI is consistent', 'design-lead', ['quality-lead'], false],
  ['The docs are accurate', 'documentation-editor', ['product-manager'], false],
] as const;
const base = { measure: null, targetDate: null, health: null, heldAs: null, check: null, threshold: null, consequence: null,
  reviewDate: null, rank: null, hardLimit: false, continuesOutcome: null, history: [seeded], lastStateChange: seeded,
  documents: [], revision: fileVersion };
const responsible = (role: string, name: string) => ({ handle: `@${name.toLowerCase()}`, name, role, filled: true, instanceId: `prs_${name.toLowerCase()}` });
const people = ['Otto', 'Noah', 'Robin', 'Casey', 'Quinn', 'Rowan', 'Iris', 'Drew'];
const items = [
  ...guardrails.map(([title, owner, contributors, hardLimit], index) => ({ ...base, key: `AGT-G${index + 1}`, type: 'guardrail',
    title, state: 'defined', owner, responsible: responsible(owner, people[index]), contributors, rank: index + 1, hardLimit,
    check: { what: `Check that ${title.toLowerCase()}`, frequency: 'weekly' },
    threshold: { value: 'To be agreed with the Owner', status: 'proposed' },
    ...(index === 0 ? { stale: true, lastReport: { atUtc: stamp, state: 'healthy', trend: 'steady' } } : {}),
    consequence: 'Work that breaks it stops until it holds again.', reviewDate: '2027-03-01',
    path: `${dataGoals}/AGT-G${index + 1}.json` })),
  { ...base, key: 'AGT-G9', type: 'outcome', title: 'Goals are visible in the Studio', state: 'active', health: 'on-track',
    owner: 'product-manager', responsible: responsible('product-manager', 'Pat'), contributors: ['design-lead'], measure: 'Every project shows its Guardrails and Outcomes on one page.',
    targetDate: '2027-01-31', path: `${dataGoals}/AGT-G9.json`,
    history: [seeded, { at: '2026-12-05T14:30:00Z', actor: 'Operator', reason: 'The Goals page work started.', from: 'proposed', to: 'active' }],
    lastStateChange: { at: '2026-12-05T14:30:00Z', actor: 'Operator', reason: 'The Goals page work started.', from: 'proposed', to: 'active' },
    documents: [{ id: 'goal-objects', key: 'AGT-W12', title: 'Goal objects', status: 'active', entryPath: 'docs/workbenches/goal-objects/index.html' }] },
];
// AGT-5558: ended Outcomes, given oldest first.
const ended = ([
  ['AGT-G12', 'The first release is out', 'dropped', 'design-lead', 'Iris', '2026-11-28T09:00:00Z', 'Owner', 'Replaced by the daily release.'],
  ['AGT-G13', 'Every project has a page with its own address and its own list of goals', 'closed', 'product-manager', 'Pat', '2026-12-04T09:00:00Z', 'Owner', 'The project ended.'],
  ['AGT-G14', 'All servers run the new version', 'achieved', 'operations-warden', 'Noah', '2026-12-10T09:00:00Z', 'Studio', 'All milestones reached'],
] as const).map(([key, title, state, owner, name, at, actor, reason]) => {
  const change = { at, actor, reason, from: 'active', to: state };
  return { ...base, key, type: 'outcome', title, state, owner, responsible: responsible(owner, name), contributors: [], archivedAt: at, measure: 'Agreed with the Owner',
    history: [seeded, change], lastStateChange: change, path: `${dataGoals}/${key}.json` };
});
const goalList = { projectName: project.id, folder: 'docs/goals', count: items.length, items, invalid: [] };

const proposed = { at: stamp, actor: '@quality-agt', reason: 'Proposed for Owner review.', from: null, to: 'draft' };
const draft = { ...base, history: [proposed], lastStateChange: proposed, key: 'AGT-G10', type: 'guardrail', title: 'Keep review churn low', state: 'draft',
  owner: '@quality-agt', ownerName: 'Quality · AGT', responsible: responsible('quality-lead', 'Quality · AGT'), contributors: [], measure: 'Review rounds per card',
  threshold: { value: 'At most two', status: 'proposed' }, path: `${dataGoals}/AGT-G10.json` };

function graphNode(id: string, type: GraphNode['type'], title: string, fields: Partial<GraphNode> = {}): GraphNode {
  return { id, type, title, key: null, state: null, stateLabel: null, kind: null, owner: null, areas: [],
    activity: null, open: null, section: null, ring: 1, value: null, partial: false, hiddenCards: 0, nextPage: null, ...fields };
}

function goalGraph(focus: string): GraphNeighbourhood {
  const goal = [...items, draft].find(item => `goal:${item.key}` === focus) ?? items[0];
  const center = graphNode(`goal:${goal.key}`, goal.type === 'guardrail' ? 'guardrail' : 'outcome', goal.title,
    { ring: 0, key: goal.key, state: goal.state, open: goal.key });
  const doc = graphNode('document:restore', 'document', 'Recovery playbook', { open: 'restore' });
  const decision = graphNode('decision:restore/verify', 'decision', 'Verify every restore',
    { key: 'DEC-1', open: 'restore' });
  const card = graphNode('card:AGT-42', 'card', 'Exercise the recovery drill',
    { key: 'AGT-42', open: 'AGT-42', state: 'ready', ring: 2 });
  const report = graphNode('report:quality/week-49', 'report', 'Weekly operating report',
    { open: 'week-49', reportTeamMember: 'quality-agt' });
  const hasRelations = goal.key === 'AGT-G1' || goal.key === 'AGT-G2';
  return { project: project.displayName, focus: center.id, budget: 120, budgetExceeded: false, hasRelations,
    facets: { kinds: [], areas: [], states: [], owners: [] }, metric: { name: 'none', fromMs: null, untilMs: null },
    nodes: hasRelations ? [center, doc, decision, card, ...(goal.key === 'AGT-G1' ? [report] : [])] : [center],
    edges: hasRelations ? [
      { from: doc.id, to: center.id, label: 'serves' },
      { from: decision.id, to: center.id, label: 'uses as criterion' },
      { from: doc.id, to: card.id, label: 'contains' },
      { from: decision.id, to: card.id, label: 'shapes' },
      ...(goal.key === 'AGT-G1' ? [{ from: report.id, to: center.id, label: 'measures' }] : []),
    ] : [] };
}

async function mockStudio(page: Page, goalRequests: string[], owner = false, connect = true) {
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'goals-mock', connectionToken: 'goals-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    if (!connect) {
      socket.close();
      return;
    }
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/**', route => {
    const url = new URL(route.request().url());
    const path = decodeURIComponent(url.pathname);
    const json = (payload: unknown) => route.fulfill({ json: payload });
    if (path === '/api/v1/studio/auth/status' || path === '/api/auth/status') return json({
      profile: 'local', bootstrapRequired: false, authenticated: true,
      user: owner ? { id: 'owner', role: 'owner', displayName: 'Studio Owner' } : null,
    });
    if (path === '/api/operator/attention') return json({ items: [], count: 0 });
    if (path.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    if (path === '/api/usage/cockpit') return json({ workspaceId: workspace.id, clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at: stamp, sessions: [] });
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path.endsWith('/cli/quota')) return json({ at: stamp, ttlSeconds: 600, snapshots: [] });
    if (path.endsWith('/quota/admission')) return json({ workspaceId: workspace.id, projects: [],
      workspace: { status: 'ok', reason: null, overrideActive: false, codingAllowed: true, hostingAllowed: true } });
    if (path === '/api/v1/workspaces' || path === '/api/workspaces') return json([workspace]);
    if (path === '/api/v1/projects') return json([project]);
    if (path === `/api/projects/${project.id}/goals`) {
      goalRequests.push(path);
      return json(owner ? { ...goalList, items: [draft, ...items], count: items.length + 1 } : goalList);
    }
    if (path === `/api/projects/${project.id}/focus-graph`) {
      return json(goalGraph(url.searchParams.get('focus') ?? ''));
    }
    if (path === `/api/projects/${project.id}/goals/${draft.key}/draft-decision`) {
      const body = route.request().postDataJSON();
      return json({ success: true, goal: { ...draft, state: 'rejected', revision: 'r2',
        lastStateChange: { ...seeded, from: 'draft', to: 'rejected', reason: body.reason } } });
    }
    // AGT-4977: a goal edit first shows who read the goal in the last 30 days.
    if (path === '/api/changes/preview') return json({
      id: 'd'.repeat(32), kind: 'goal', objectId: `${project.id}:${draft.key}`, action: 'edit', atUtc: stamp,
      usedBy: [{ kind: 'team-member', id: 'prs_quality', label: 'Quality · AGT', detail: '3 runs' }],
      unheldRelations: [], openCards: [], runningDecisions: [], weeklyCost: null, violations: [], blocked: false,
    });
    if (path === `/api/workspaces/${workspace.id}/team-members`) return json({ teamMembers: [] });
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
  test(`goals page shows Guardrails by rank beside Outcomes on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    const goalRequests: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await mockStudio(page, goalRequests);

    await page.goto('/#/workspace/team/goals%3APROJ-002', { waitUntil: 'domcontentloaded' });
    await expect(page).toHaveURL(/#\/workspace\/team\/goals%3APROJ-002/);
    const goals = page.getByTestId('goals-page');
    await expect(page.getByRole('heading', { level: 1, name: 'Goals', exact: true })).toBeVisible();
    await expect(goals.getByTestId('goals-project')).toHaveText(project.displayName);

    await goals.getByRole('tab', { name: 'Goal board' }).click();
    const guardrailLane = goals.getByTestId('goals-lane-guardrails');
    const outcomeLane = goals.getByTestId('goals-lane-outcomes');
    await expect(guardrailLane.locator('article')).toHaveCount(8);
    await expect(guardrailLane.getByTestId('goals-guardrail-count')).toHaveText('8');
    await expect(guardrailLane.locator('article h3')).toHaveText(guardrails.map(([title]) => title));
    await expect(guardrailLane.getByTestId('goal-rank')).toHaveText(guardrails.map((_, index) => new RegExp(`^Rank\\s*${index + 1}$`)));
    await expect(guardrailLane.getByTestId('goal-hard-limit')).toHaveCount(2);
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-hard-limit')).toHaveText('Hard limit');
    await expect(goals.getByTestId('goal-AGT-G2').getByTestId('goal-hard-limit')).toBeVisible();
    await expect(goals.getByTestId('goal-AGT-G3').getByTestId('goal-hard-limit')).toHaveCount(0);
    await expect(guardrailLane.getByTestId('goal-threshold-proposed')).toHaveCount(8);
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-responsible-name')).toHaveText('Otto');
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-contributors')).toHaveText('Operations warden, Quality lead');
    await expect(goals.getByTestId('goal-state-AGT-G1')).toContainText('Defined');
    await expect(goals.getByTestId('goal-stale-AGT-G1')).toHaveAttribute('data-tone', 'neutral');
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-report-summary')).toContainText('healthy · steady');
    await expect(goals.getByTestId('goal-stale-AGT-G2')).toHaveCount(0);

    await expect(guardrailLane.getByRole('heading', { name: 'Defined 8' })).toBeVisible();
    await expect(outcomeLane.getByRole('heading', { name: 'Active 1' })).toBeVisible();
    await expect(outcomeLane.locator('article')).toHaveCount(1);
    await expect(goals.getByTestId('goal-state-AGT-G9')).toContainText('Active');
    await expect(goals.getByTestId('goal-health-AGT-G9')).toContainText('On track');
    await expect(goals.getByTestId('goal-AGT-G9').getByTestId('goal-last-change')).toContainText('The Goals page work started.');
    await expect(goals.getByTestId('goal-document-goal-objects')).toContainText('AGT-W12');
    await expect(goals.getByTestId('goal-document-goal-objects')).toContainText('Goal objects');

    // Desktop puts the lanes side by side, the phone stacks them.
    const guardrailBox = (await guardrailLane.boundingBox())!;
    const outcomeBox = (await outcomeLane.boundingBox())!;
    if (device === 'desktop') expect(outcomeBox.x).toBeGreaterThan(guardrailBox.x + guardrailBox.width - 1);
    else expect(outcomeBox.y).toBeGreaterThan(guardrailBox.y + guardrailBox.height - 1);
    expect(await goals.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);

    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(goals.getByTestId('goal-AGT-G1')).toBeVisible();
      await page.screenshot({ animations: 'disabled', path: join(resultDir, `goals-page-${device}-${theme}.png`) });
      await outcomeLane.scrollIntoViewIfNeeded();
      await outcomeLane.screenshot({ animations: 'disabled', path: join(resultDir, `goals-page-${device}-${theme}-outcomes.png`) });
      await goals.getByTestId('goals-project').scrollIntoViewIfNeeded();
    }
    expect(goalRequests.length).toBeGreaterThanOrEqual(1);
    expect(pageErrors).toEqual([]);

    await goals.getByTestId('goal-document-goal-objects').click();
    await expect(page).toHaveURL(/\/workbenches\/goal-objects/);
  });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`Owner can reject a goal Draft on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    await mockStudio(page, [], true);
    await page.goto('/#/workspace/team/goals%3APROJ-002', { waitUntil: 'domcontentloaded' });
    await page.getByRole('button', { name: /Keep review churn low/ }).click();
    const card = page.getByTestId(`goal-${draft.key}`);
    await expect(card.getByTestId('goal-responsible-name')).toHaveText('Quality · AGT');
    await expect(card.getByTestId(`goal-state-${draft.key}`)).toHaveText('Draft');
    await card.getByRole('button', { name: 'Review draft' }).click();
    await card.getByRole('combobox', { name: /Decision/ }).selectOption('rejected');
    await card.getByLabel('Reason').fill('The delivery Guardrail already covers this.');
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await card.screenshot({ animations: 'disabled', path: join(resultDir, `goal-draft-review-${device}-${theme}.png`) });
    }
    const preview = page.waitForRequest(request => request.url().endsWith('/api/changes/preview'));
    await card.getByRole('button', { name: 'Save decision' }).click();
    expect((await preview).postDataJSON()).toEqual({ kind: 'goal', id: `${project.id}:${draft.key}`, change: { action: 'edit' } });
    await expect(card.getByTestId('change-used-by')).toContainText('Quality · AGT');
    const request = page.waitForRequest(request => request.url().endsWith('/draft-decision'));
    await card.getByTestId('change-preview-confirm').click();
    const saved = await request;
    expect(saved.postDataJSON()).toEqual({
      outcome: 'rejected', reason: 'The delivery Guardrail already covers this.', expectedRevision: fileVersion,
    });
    expect(saved.headers()['x-change-preview']).toBe('d'.repeat(32));
    await expect(card.getByTestId(`goal-state-${draft.key}`)).toHaveText('Rejected');
    await expect(card.getByTestId('goal-last-change')).toContainText('The delivery Guardrail already covers this.');
  });
}


for (const [device, viewport] of [
  ['1440', { width: 1440, height: 900 }], ['390', { width: 390, height: 844 }],
] as const) {
  test(`Open and Archive separate the goals at ${device} px`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await mockStudio(page, []);
    await page.route(`**/api/projects/${project.id}/goals`, route => route.fulfill({ json: { ...goalList, items: [...items, ...ended], count: 12 } }));
    await page.goto('/#/workspace/team/goals:PROJ-002');
    const view = page.getByTestId('goals-page');
    const noSidewaysScroll = async () => {
      expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
      expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    };
    mkdirSync(resultDir, { recursive: true });
    const capture = async (name: string) => {
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ animations: 'disabled', path: join(resultDir, `${name}-${device}-${theme}.png`) });
      }
    };
    await expect(view.getByRole('table', { name: 'Goals', exact: true }).locator('tbody tr')).toHaveCount(items.length);
    await expect(view).not.toContainText('All servers run the new version');
    await noSidewaysScroll();
    await capture('goals-open');

    await view.getByRole('tab', { name: /^Archive/ }).click();
    const rows = view.getByTestId('goals-archive').locator('tbody tr');
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(0)).toContainText('All servers run the new version');
    await expect(rows.nth(0).getByRole('cell')).toContainText(['Achieved', 'Noah', '10 Dec 2026']);
    await expect(rows.nth(1).getByRole('cell')).toContainText(['Closed', 'Pat', '4 Dec 2026']);
    await expect(rows.nth(2).getByRole('cell')).toContainText(['Dropped', 'Iris', '28 Nov 2026']);
    // Every column stands inside the table's own area.
    const area = view.locator('.goals__table-scroll');
    expect(await area.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    await noSidewaysScroll();
    await capture('goals-archive');
    expect(errors).toEqual([]);
  });
}

for (const [device, viewport] of [
  ['1440', { width: 1440, height: 900 }], ['390', { width: 390, height: 844 }],
] as const) {
  test(`All projects has the same Open and Archive tabs at ${device} px`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await mockStudio(page, []);
    const second = { ...project, id: 'PROJ-003', displayName: 'Second Project', shortCode: 'SEC' };
    const answer = (projectName: string, goals: readonly unknown[]) => ({ projectName, folder: 'goals', count: goals.length, items: goals, invalid: [] });
    await page.route(/\/api\/v1\/workspaces(\?|$)/, route => route.fulfill({ json: [{ ...workspace, projects: [project, second] }] }));
    await page.route(/\/api\/v1\/projects(\?|$)/, route => route.fulfill({ json: [project, second] }));
    await page.route(`**/api/projects/${project.id}/goals`, route => route.fulfill({ json: answer(project.id, [...items, ended[0], ended[2]]) }));
    await page.route(`**/api/projects/${second.id}/goals`, route => route.fulfill({ json: answer(second.id, [ended[1]]) }));
    await page.goto('/#/workspace/team/goals');
    const view = page.getByTestId('workspace-goals');
    const rows = view.getByTestId('workspace-goal-row');
    await expect(rows).toHaveCount(items.length);
    // The navigation counts what Open lists.
    if (device === '1440') await expect(page.getByTestId('studio-nav-count-goals')).toHaveText(String(items.length));
    await view.getByRole('tab', { name: /^Archive/ }).click();
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(0)).toContainText('10 Dec 2026');
    await expect(rows.nth(1)).toContainText('Second Project');
    await expect(rows.nth(1)).toContainText('Closed');
    await expect(rows.nth(2)).toContainText('Dropped');
    // The long title wraps instead of being cut off.
    expect(await rows.nth(1).locator('.workspace-goals__title').evaluate(element => element.scrollWidth > element.closest('td')!.clientWidth)).toBe(false);
    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ animations: 'disabled', path: join(resultDir, `workspace-goals-archive-${device}-${theme}.png`) });
    }
    await view.getByRole('tab', { name: /^Open/ }).click();
    await expect(rows).toHaveCount(items.length);
    expect(errors).toEqual([]);
  });
}

test('selects a goal and traces it on the System Canvas', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await mockStudio(page, []);
  await page.goto('/#/workspace/team/goals:PROJ-002');
  const view = page.getByTestId('goals-page');
  const table = view.getByRole('table', { name: 'Goals' });
  await expect(view.getByTestId('goals-project')).toHaveText(project.displayName);
  await expect(view).not.toContainText(project.id);
  await expect(table.getByRole('columnheader')).toHaveText(['Goal', 'Responsible', 'Decisions', 'Cards', 'Measured trend', 'Status']);
  await expect(table.locator('tbody tr')).toHaveCount(items.length);
  const detail = view.getByRole('complementary', { name: 'Goal details' });
  const secure = table.getByRole('row', { name: /The software is secure/ });
  await expect(secure.getByTestId('goal-responsible-name')).toHaveText('Otto');
  await expect(secure.getByRole('cell')).toHaveText([/Otto/, '1', '1', 'Steady', 'Defined']);
  await expect(detail.getByText('Measured trend')).toBeVisible();
  await expect(detail.getByTestId('goal-threshold')).toContainText('To be agreed with the Owner');
  await expect(detail.getByRole('link', { name: /Verify every restore/ })).toBeVisible();
  await expect(detail.getByRole('link', { name: /Exercise the recovery drill/ })).toHaveCount(1);
  await expect(detail.getByRole('link', { name: /Weekly operating report/ })).toBeVisible();
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ animations: 'disabled', path: join(resultDir, `goals-lineage-${theme}.png`) });
  }

  const recovery = table.getByRole('button', { name: /The installation is recoverable/ });
  await recovery.focus();
  await recovery.press('Enter');
  await expect(recovery).toHaveAttribute('aria-current', 'true');
  await expect(detail.getByRole('heading', { name: 'The installation is recoverable' })).toBeVisible();
  await expect(detail.getByRole('link', { name: /Weekly operating report/ })).toHaveCount(0);

  const lookup = page.waitForRequest(request => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/focus-graph') && url.searchParams.get('focus') === 'goal:AGT-G2'
      && !url.searchParams.has('lineage');
  });
  await detail.getByRole('button', { name: 'Trace on System Canvas' }).click();
  await lookup;
  await expect(view.getByRole('tab', { name: 'System Canvas' })).toHaveAttribute('aria-selected', 'true');
  const canvas = view.getByTestId('focus-graph');
  await expect(canvas.getByTestId('graph-current')).toHaveText('The installation is recoverable');
  await expect(canvas.getByRole('complementary', { name: 'Graph outline' })).toBeVisible();
  await page.mouse.move(0, 0);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ animations: 'disabled', path: join(resultDir, `goals-canvas-${theme}.png`) });
  }
  await canvas.getByRole('group', { name: 'Depth' }).getByRole('button', { name: '3' }).click();
  await expect(view.getByRole('tab', { name: 'System Canvas' })).toHaveAttribute('aria-selected', 'true');
  await expect(canvas.getByTestId('graph-current')).toHaveText('The installation is recoverable');

  await view.getByRole('tab', { name: /^Open/ }).click();
  await expect(recovery).toHaveAttribute('aria-current', 'true');
  await page.goto('/#/workspace/team/goals:PROJ-002?focus=AGT-G9');
  await expect(detail.getByRole('heading', { name: 'Goals are visible in the Studio' })).toBeFocused();
  expect(errors).toEqual([]);
});


test('keeps the Team breadcrumb above the offline banner on Goals', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockStudio(page, [], false, false);
  await page.goto('/#/workspace/team/goals:PROJ-002');
  const breadcrumb = page.getByRole('button', { name: '← Team', exact: true });
  const banner = page.getByTestId('offline-banner');
  await expect(banner).toBeVisible();
  expect((await breadcrumb.boundingBox())!.y).toBeLessThan((await banner.boundingBox())!.y);
  await breadcrumb.click();
  await expect(page.getByTestId('team-page')).toBeVisible();
});

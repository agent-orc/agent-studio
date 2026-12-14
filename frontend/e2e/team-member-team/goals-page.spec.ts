import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

// Goals in the Team view, including Owner review of team member drafts.
const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results/team-member-team';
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
const items = [
  ...guardrails.map(([title, owner, contributors, hardLimit], index) => ({ ...base, key: `AGT-G${index + 1}`, type: 'guardrail',
    title, state: 'defined', owner, contributors, rank: index + 1, hardLimit,
    check: { what: `Check that ${title.toLowerCase()}`, frequency: 'weekly' },
    threshold: { value: 'To be agreed with the Owner', status: 'proposed' },
    ...(index === 0 ? { stale: true, lastReport: { atUtc: stamp, state: 'healthy', trend: 'steady' } } : {}),
    consequence: 'Work that breaks it stops until it holds again.', reviewDate: '2027-03-01',
    path: `${dataGoals}/AGT-G${index + 1}.json` })),
  { ...base, key: 'AGT-G9', type: 'outcome', title: 'Goals are visible in the Studio', state: 'active', health: 'on-track',
    owner: 'product-manager', contributors: ['design-lead'], measure: 'Every project shows its Guardrails and Outcomes on one page.',
    targetDate: '2027-01-31', path: `${dataGoals}/AGT-G9.json`,
    history: [seeded, { at: '2026-12-05T14:30:00Z', actor: 'Operator', reason: 'The Goals page work started.', from: 'proposed', to: 'active' }],
    lastStateChange: { at: '2026-12-05T14:30:00Z', actor: 'Operator', reason: 'The Goals page work started.', from: 'proposed', to: 'active' },
    documents: [{ id: 'goal-objects', key: 'AGT-W12', title: 'Goal objects', status: 'active', entryPath: 'docs/workbenches/goal-objects/index.html' }] },
];
const goalList = { projectName: project.displayName, folder: 'docs/goals', count: items.length, items, invalid: [] };

const proposed = { at: stamp, actor: '@quality-agt', reason: 'Proposed for Owner review.', from: null, to: 'draft' };
const draft = { ...base, history: [proposed], lastStateChange: proposed, key: 'AGT-G10', type: 'guardrail', title: 'Keep review churn low', state: 'draft',
  owner: '@quality-agt', ownerName: 'Quality · AGT', contributors: [], measure: 'Review rounds per card',
  threshold: { value: 'At most two', status: 'proposed' }, path: `${dataGoals}/AGT-G10.json` };

async function mockStudio(page: Page, goalRequests: string[], owner = false) {
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'goals-mock', connectionToken: 'goals-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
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

    await page.goto('/#/workspace/team', { waitUntil: 'domcontentloaded' });
    await page.getByRole('button', { name: `${project.displayName} · Goals` }).click();
    await expect(page).toHaveURL(/#\/workspace\/team\/goals%3APROJ-002/);
    const goals = page.getByTestId('goals-page');
    await expect(page.getByRole('heading', { level: 1, name: 'Goals' })).toBeVisible();
    await expect(goals.getByTestId('goals-project')).toHaveText(project.displayName);

    const guardrailLane = goals.getByTestId('goals-lane-guardrails');
    const outcomeLane = goals.getByTestId('goals-lane-outcomes');
    await expect(guardrailLane.locator('article')).toHaveCount(8);
    await expect(guardrailLane.getByTestId('goals-guardrail-count')).toHaveText('8');
    await expect(guardrailLane.getByRole('heading', { level: 3 })).toHaveText(guardrails.map(([title]) => title));
    await expect(guardrailLane.getByTestId('goal-rank')).toHaveText(guardrails.map((_, index) => new RegExp(`^Rank\\s*${index + 1}$`)));
    await expect(guardrailLane.getByTestId('goal-hard-limit')).toHaveCount(2);
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-hard-limit')).toHaveText('Hard limit');
    await expect(goals.getByTestId('goal-AGT-G2').getByTestId('goal-hard-limit')).toBeVisible();
    await expect(goals.getByTestId('goal-AGT-G3').getByTestId('goal-hard-limit')).toHaveCount(0);
    await expect(guardrailLane.getByTestId('goal-threshold-proposed')).toHaveCount(8);
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-owner')).toHaveText('Security officer');
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-contributors')).toHaveText('Operations warden, Quality lead');
    await expect(goals.getByTestId('goal-state-AGT-G1')).toContainText('Defined');
    await expect(goals.getByTestId('goal-stale-AGT-G1')).toHaveAttribute('data-tone', 'neutral');
    await expect(goals.getByTestId('goal-AGT-G1').getByTestId('goal-report-summary')).toContainText('healthy · steady');
    await expect(goals.getByTestId('goal-stale-AGT-G2')).toHaveCount(0);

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
      await page.screenshot({ path: join(resultDir, `goals-page-${device}-${theme}.png`) });
      await outcomeLane.scrollIntoViewIfNeeded();
      await outcomeLane.screenshot({ path: join(resultDir, `goals-page-${device}-${theme}-outcomes.png`) });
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
    const card = page.getByTestId(`goal-${draft.key}`);
    await expect(card.getByTestId('goal-owner')).toHaveText('Quality · AGT');
    await expect(card.getByTestId(`goal-state-${draft.key}`)).toHaveText('Draft');
    await card.getByRole('button', { name: 'Review draft' }).click();
    await card.getByLabel('Decision').selectOption('rejected');
    await card.getByLabel('Reason').fill('The delivery Guardrail already covers this.');
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await card.screenshot({ path: join(resultDir, `goal-draft-review-${device}-${theme}.png`) });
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

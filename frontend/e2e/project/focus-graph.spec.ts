import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { GraphEdge, GraphNode } from '../../src/app/features/focus-graph/focus-graph.model';
import { api } from '../helpers/api';
import { createJob } from '../helpers/jobs';
import { setTheme } from '../helpers/theme';

const project = {
  sourceType: 'local-folder', id: 'PROJ-900', displayName: 'Recovery', shortCode: 'REC',
  workspaceId: 'ws-recovery', storageLocation: '/mock/tasks/recovery', rootPath: '/mock/recovery',
  repositoryPath: '/mock/recovery', sortOrder: 0, archived: false, urls: [],
};
const stamp = '2026-12-01T10:00:00Z';
const workspace = { id: project.workspaceId, displayName: 'Product Engineering', isDefault: true, projects: [project] };
const plan = 'document:restore-drills';
const goal = 'goal:REC-G1';
const empty = 'document:checklist';
const decision = 'decision:restore-drills:DR-D1';
const owner = 'persona:operations-warden';
const reviewer = 'persona:quality-lead';
const outcome = 'goal:REC-G2';
const report = 'document:recovery-evidence';
const card1 = 'card:REC-24';
const card2 = 'card:REC-31';
const card3 = 'card:REC-43';
const audit = 'card:REC-65';
const draft = 'planned:restore-drills:3';
const drill = {
  id: 'restore-drills', title: 'Restore drills', key: 'REC-W8', summary: 'Practice restoring the service.',
  status: 'active', state: 'in-delivery', stateLabel: 'In delivery', kind: 'plan',
  valid: true, sourceTaskKeys: [], relatedTaskKeys: [], updatedAtUtc: stamp, entryPath: 'docs/workbenches/restore-drills/index.html',
};
const objective = {
  key: 'REC-G1', type: 'guardrail', title: 'The service stays recoverable', state: 'healthy',
  owner: 'operations-warden', contributors: ['quality-lead'], hardLimit: true, rank: 1,
  history: [], documents: [drill],
};
const node = (id: string, type: GraphNode['type'], title: string, init: Partial<GraphNode> = {}): GraphNode => ({
  id, type, title, ring: 0, key: null, owner: null, kind: null, stateLabel: null, state: null, activity: stamp,
  open: id.split(':')[1] ?? null, section: null, areas: [], value: null, partial: false, hiddenCards: 0, nextPage: null, ...init,
});
const nodes = [
  node(plan, 'document', drill.title, { key: drill.key, kind: 'plan', stateLabel: 'In delivery', value: 178_672, partial: true }),
  node(goal, 'guardrail', objective.title, { key: 'REC-G1', state: 'healthy' }),
  node(decision, 'decision', 'Rehearse from a clean host', { key: 'DR-D1', state: 'decided', value: 144_840, partial: true }),
  node(owner, 'persona', 'Operations warden'),
  node(reviewer, 'persona', 'Quality lead'),
  node(outcome, 'outcome', 'Restore in under one hour', { key: 'REC-G2', state: 'achieved' }),
  node(report, 'document', 'Recovery evidence', { key: 'REC-W6', kind: 'research', stateLabel: 'Published' }),
  node(card1, 'card', 'Seed an isolated restore', { key: 'REC-24', state: '6-completed', value: 24_610, section: 'Drill setup' }),
  node(card2, 'card', 'Replay the backup', { key: 'REC-31', state: '6-completed', value: 120_230 }),
  node(card3, 'card', 'Record recovery time', { key: 'REC-43', state: '3-progress', value: 33_832 }),
  node(draft, 'card', 'Rehearse rollback', { open: drill.id, state: 'planned', stateLabel: 'Planned' }),
  node(audit, 'card', 'Check the backup age', { key: 'REC-65', state: '2-ready' }),
  node(empty, 'document', 'On-call checklist', { key: 'REC-W10', stateLabel: 'Draft' }),
];
const edge = (from: string, to: string, label: string): GraphEdge => ({ from, to, label });
const edges = [
  edge(plan, goal, 'serves'), edge(plan, decision, 'contains'), edge(owner, plan, 'owns'),
  edge(plan, card1, 'contains'), edge(plan, card2, 'contains'), edge(plan, card3, 'contains'), edge(plan, draft, 'contains'),
  edge(decision, card1, 'shapes'), edge(decision, card2, 'shapes'), edge(decision, draft, 'shapes'),
  edge(owner, goal, 'owns'), edge(reviewer, goal, 'contributes to'), edge(outcome, goal, 'then held as'),
  edge(reviewer, report, 'owns'), edge(report, outcome, 'serves'), edge(report, audit, 'contains'),
];
const rings: Record<string, string[][]> = {
  [plan]: [[plan], [goal, decision, owner, card1, card2, card3, draft], [reviewer, outcome], [report]],
  [goal]: [[goal], [plan, owner, reviewer, outcome], [decision, card1, card2, card3, draft, report], [audit]],
  [empty]: [[empty]],
  [decision]: [[decision], [plan, card1, card2, draft], [goal, owner, card3], [reviewer, outcome]],
};
const facets = {
  kinds: [{ value: 'plan', label: 'Plan' }, { value: 'research', label: 'Research' }],
  areas: [{ value: 'observation', label: 'Observation' }],
  states: [{ value: 'card:planned', label: 'Planned' }],
  owners: [{ value: 'operations-warden', label: 'Operations warden' }],
};

async function mockStudio(page: Page) {
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'focus-graph', connectionToken: 'focus-graph',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/**', route => {
    const url = new URL(route.request().url());
    const path = decodeURIComponent(url.pathname);
    const json = (payload: unknown) => route.fulfill({ json: payload });
    if (path === '/api/v1/studio/auth/status') return json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
    if (path === '/api/watch-paths') return json([{ name: project.displayName, path: project.storageLocation, rootPath: project.rootPath }]);
    if (path === '/api/v1/workspaces' || path === '/api/workspaces') return json([workspace]);
    if (path === '/api/v1/projects') return json([project]);
    if (path.endsWith('/goals')) return json({ projectName: project.displayName, items: [objective], invalid: [] });
    if (path.endsWith('/quota/admission')) return json({ workspaceId: workspace.id, projects: [],
      workspace: { status: 'ok', reason: null, overrideActive: false, codingAllowed: true, hostingAllowed: true } });
    if (path === '/api/workbenches') return json({ items: [{ projectName: project.displayName, workbench: drill }] });
    if (path.endsWith('/workbenches')) return json({ projectName: project.displayName, items: [drill] });
    if (path.endsWith('/workbenches/restore-drills')) return json({ workbench: drill, html: '<h1>Restore drills</h1>' });
    if (path.endsWith('/personas')) return json({ personas: [] });
    if (path.endsWith('/usage/cockpit')) return json({ workspaceId: workspace.id, clis: [], cost: null });
    if (path.endsWith('/cli/quota')) return json({ at: stamp, ttlSeconds: 600, snapshots: [] });
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path.endsWith('/pending')) return json({ pending: [] });
    if (path.includes('/tasks/archive')) return json({ items: [], total: 0 });
    if (path.endsWith('/board') || path.endsWith('/grouped')) return json({
      backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
      codeNotComplete: [], autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
    });
    if (!path.endsWith('/focus-graph')) return route.continue();
    const query = url.searchParams;
    if (query.get('focus') === 'card:missing') return route.fulfill({ status: 404, json: { error: 'Missing' } });
    const center = query.get('focus') ?? plan;
    const metric = query.get('metric') ?? 'none';
    const types = query.get('types')?.split(',');
    const rows = rings[center].slice(0, Number(query.get('depth') ?? 2) + 1);
    const returned = rows.flatMap((ids, ring) => ids.map(id => nodes.find(item => item.id === id)!)
      .filter(item => ring === 0 || !types || types.includes(item.type))
      .map(item => ({ ...item, value: metric === 'none' ? null : item.value, ring })));
    return json({
      project: project.displayName, focus: center, nodes: returned, facets, budget: 120,
      edges: edges.filter(link => returned.some(item => item.id === link.from) && returned.some(item => item.id === link.to)),
      budgetExceeded: query.get('state') === 'card:planned', hasRelations: rows.length > 1,
      metric: { name: metric, fromMs: metric === 'tokens' ? 1795653600000 : null, untilMs: null },
    });
  });
}

const graphRoute = '/#/projects/PROJ-900/graph';
const point = (page: Page, id: string) => page.locator(`[data-graph-node="${id}"]`);

for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
  test(`focus graph evidence at ${viewport.width}px`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport);
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await mockStudio(page);
    const results = process.env.JOB_RESULTS_DIR ?? testInfo.outputDir;
    mkdirSync(results, { recursive: true });

    for (const [mode, focus, depth, metric] of [
      ['document-tokens', plan, 2, 'tokens'], ['goal', goal, 3, 'none'], ['empty', empty, 2, 'none'],
    ] as const) {
      await page.goto(`${graphRoute}?focus=${encodeURIComponent(focus)}&depth=${depth}&metric=${metric}`);
      const graph = page.getByTestId('focus-graph');
      await expect(graph.getByTestId('graph-current')).toHaveText(nodes.find(item => item.id === focus)!.title);
      if (mode === 'empty') await expect(graph.getByText('No relations are recorded for this object.')).toBeVisible();
      else {
        await expect(point(page, focus)).toHaveAttribute('data-ring', '0');
        await expect(graph.getByRole('complementary', { name: 'Graph outline' })).toBeVisible();
        if (mode === 'goal') await expect(point(page, audit)).toHaveAttribute('data-ring', '3');
      }
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
        await page.screenshot({ animations: 'disabled', path: join(results, `focus-graph-${mode}-${viewport.width}-${theme}.png`) });
      }
      expect(await graph.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    }
    expect(errors).toEqual([]);
  });
}

test('document and goal entries share filters and support keyboard focus and object opening', async ({ page }) => {
  await mockStudio(page);
  await page.goto('/#/projects/recovery/workbenches/restore-drills');
  await page.getByRole('button', { name: 'Show in graph' }).click();
  await expect(page.getByTestId('graph-current')).toHaveText(drill.title);
  await page.getByLabel('Size by').selectOption('tokens');
  await page.getByRole('button', { name: 'Card', exact: true }).click();
  await expect(page).toHaveURL(/projects\/PROJ-900\/graph.*metric=tokens.*types=card/);
  await expect(point(page, decision)).toHaveCount(0);
  await expect(point(page, card2)).toHaveAccessibleName(/120,230 tokens/);

  await page.goBack();
  await expect(page.getByRole('button', { name: 'Card', exact: true })).toHaveAttribute('aria-pressed', 'false');
  await page.goForward();
  await expect(page.getByRole('button', { name: 'Card', exact: true })).toHaveAttribute('aria-pressed', 'true');
  await page.reload();
  await expect(page.getByLabel('Size by')).toHaveValue('tokens');
  await expect(page.getByRole('button', { name: 'Card', exact: true })).toHaveAttribute('aria-pressed', 'true');
  await page.getByRole('button', { name: 'Card', exact: true }).click();
  await expect(point(page, goal)).toBeVisible();
  await point(page, plan).press('ArrowRight');
  await expect(point(page, goal)).toBeFocused();
  await page.keyboard.press('Space');
  await expect(page.getByTestId('graph-current')).toHaveText(objective.title);
  await point(page, goal).press('Escape');
  await expect(page.getByTestId('graph-current')).toHaveText(drill.title);
  await point(page, goal).press('Enter');
  const goalArticle = page.getByTestId('goal-REC-G1');
  const goalHeading = goalArticle.getByRole('heading', { name: objective.title });
  await expect(page).toHaveURL(/#\/workspace\/team\/goals%3APROJ-900\?workspace=ws-recovery&focus=REC-G1$/);
  await expect(goalHeading).toBeFocused();
  await page.goBack();
  await expect(page.getByTestId('graph-current')).toHaveText(drill.title);
  await page.goForward();
  await expect(goalHeading).toBeFocused();
  await page.reload();
  await expect(goalHeading).toBeFocused();
  await goalArticle.getByRole('button', { name: 'Show in graph' }).click();
  await expect(page.getByTestId('graph-current')).toHaveText(objective.title);
  await expect(page).toHaveURL(/focus=goal%3AREC-G1/);
  await point(page, plan).dblclick();
  await expect(page.getByTestId('workbench-viewer').getByRole('button', { name: 'Show in graph' })).toBeVisible();
});

test('top-level entry and budget and unavailable states remain navigable', async ({ page }) => {
  await mockStudio(page);
  await page.goto('/#/projects/recovery/board');
  await page.getByTestId('studio-ab-graph').click();
  await expect(page.getByTestId('graph-current')).toHaveText(drill.title);
  await page.getByText('Filters', { exact: true }).click();
  await page.getByRole('combobox', { name: 'State', exact: true }).selectOption('card:planned');
  await expect(page.getByTestId('focus-graph').getByRole('status')).toContainText('120-node budget');
  await expect(page).toHaveURL(/state=card%3Aplanned/);
  await page.goto(`${graphRoute}?focus=card%3Amissing`);
  await expect(page.getByTestId('focus-graph').getByRole('alert')).toContainText('This graph object could not be found.');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.getByRole('button', { name: 'More navigation' }).click();
  await page.getByRole('menuitem', { name: 'Graph' }).click();
  await expect(page.getByTestId('graph-current')).toHaveText(drill.title);
});

test('task toolbar opens the selected card in the live neighbourhood endpoint', async ({ page }) => {
  const [watch] = await api<{ name: string; path: string }[]>('/api/watch-paths');
  const title = 'Standalone graph navigation card';
  const job = await createJob({ title, watchPath: watch.path, fixture: false });
  try {
    await page.setViewportSize({ width: 1024, height: 900 });
    await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watch.path)}`);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const overflow = page.getByTestId('studio-triage-overflow-btn');
      await overflow.click();
      await page.getByRole('menuitem', { name: 'Show in graph' }).click();
      await expect(page.getByTestId('graph-current')).toHaveText(title);
      await expect(page.getByText('No relations are recorded for this object.')).toBeVisible();
      await page.getByRole('button', { name: 'Open card' }).click();
      await expect(overflow).toBeVisible();
    }
  } finally {
    await api(`/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watch.path)}`, { method: 'DELETE' });
  }
});

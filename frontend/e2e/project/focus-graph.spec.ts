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
const owner = 'team member:operations-warden';
const reviewer = 'team member:quality-lead';
const outcome = 'goal:REC-G2';
const report = 'document:recovery-evidence';
const published = 'report:recovery-review';
const northStar = 'document:nordstern';
const card1 = 'card:REC-24';
const card2 = 'card:REC-31';
const card3 = 'card:REC-43';
const audit = 'card:REC-65';
const draft = 'planned:restore-drills:3';
const drill = {
  id: 'restore-drills', title: 'Restore drills', key: 'REC-W8', summary: 'Practice restoring the service.',
  status: 'active', state: 'in-delivery', stateLabel: 'In delivery', kind: 'plan',
  decisionEntries: [{ id: 'DR-D1', title: 'Rehearse from a clean host', status: 'assumed', options: { A: 'Clean host' }, assumedOption: 'A' }],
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
  node(northStar, 'document', 'North Star'),
  node(published, 'report', 'Operations warden report', { reportTeamMember: 'operations-warden' }),
  node(plan, 'document', drill.title, { key: drill.key, kind: 'plan', stateLabel: 'In delivery', totalCards: 4, completedCards: 2, plannedCards: 2, openDecisions: 0, assumedDecisions: 1, value: 178_672, partial: true }),
  node(goal, 'guardrail', objective.title, { key: 'REC-G1', state: 'healthy', health: 'Healthy' }),
  node(decision, 'decision', 'Rehearse from a clean host', { key: 'DR-D1', state: 'assumed', value: 144_840, partial: true }),
  node(owner, 'team-member', 'Operations warden'),
  node(reviewer, 'team-member', 'Quality lead'),
  node(outcome, 'outcome', 'Restore in under one hour', { key: 'REC-G2', state: 'achieved' }),
  node(report, 'document', 'Recovery evidence', { key: 'REC-W6', kind: 'research', stateLabel: 'Published' }),
  node(card1, 'card', 'Seed an isolated restore', { key: 'REC-24', state: '6-completed', value: 24_610, section: 'Drill setup', planGroup: 'Rehearse from a clean host' }),
  node(card2, 'card', 'Replay the backup', { key: 'REC-31', state: '6-completed', value: 120_230 }),
  node(card3, 'card', 'Record recovery time', { key: 'REC-43', state: '3-progress', value: 33_832 }),
  node(draft, 'card', 'Rehearse rollback', { key: 'DR-4', open: drill.id, state: 'planned', stateLabel: 'Planned', planGroup: 'Rehearse from a clean host' }),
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
const panelEdges = [
  ...edges, edge(reviewer, plan, 'contributes to'), edge(decision, goal, 'uses as criterion'),
  edge(plan, report, 'superseded by'), edge(owner, decision, 'awaits confirmation'),
  edge(published, goal, 'measures'), edge(published, plan, 'measures its goals'),
  edge(owner, published, 'published last'), edge(owner, card1, 'opened'),
  edge(card1, card2, 'depends on'), edge(card3, card1, 'depends on'), edge(card1, plan, 'changes document'),
];
function panelResponse(projectName: string, focus: string, query: URLSearchParams) {
  const relevant = panelEdges.filter(link => link.from === focus || link.to === focus);
  const relations = query.get('relations')?.split(',') ?? [];
  const visible = relevant.filter(link => !relations.length || relations.includes(link.label));
  const neighbors = new Set(visible.flatMap(link => [link.from, link.to]));
  const chains: Record<string, string[]> = {
    [plan]: [northStar, goal, plan], [goal]: [northStar, goal],
    [decision]: [northStar, goal, plan, decision], [draft]: [northStar, goal, plan, decision, draft],
    [card1]: [northStar, goal, plan, decision, card1], [empty]: [empty],
  };
  return {
    project: projectName, focus,
    nodes: [nodes.find(item => item.id === focus)!, ...nodes.filter(item => item.id !== focus && neighbors.has(item.id))
      .map(item => ({ ...item, ring: 1 }))],
    edges: visible, facets, budget: 120, budgetExceeded: false, hasRelations: !!visible.length,
    metric: { name: 'none' },
    lineage: (chains[focus] ?? []).map(id => ({
      node: nodes.find(item => item.id === id)!, alternatives: id === plan ? [nodes.find(item => item.id === outcome)!] : [],
    })),
  };
}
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

async function mockStudio(page: Page, referenceFixtures = false) {
  const sentReferences: { id: string; role: string; ts: string; text: string }[] = [];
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
    if (path.endsWith('/workbenches/restore-drills')) return json({
      workbench: drill,
      html: `<!doctype html><meta name="viewport" content="width=device-width, initial-scale=1">
        <style>
          body { margin: 0; font: 16px/1.5 system-ui; color: #172447; background: #e8edfb; }
          header, section { padding: clamp(16px, 4vw, 36px); }
          header { color: white; background: #2c50d0; }
          h1 { font-size: clamp(24px, 4vw, 40px); line-height: 1.15; margin-block: 0 16px; }
          table { border-collapse: collapse; width: 100%; }
          th, td { padding: 8px; border-bottom: 1px solid #bbc6e9; text-align: left; }
          @media (prefers-color-scheme: dark) {
            body { color: #e8edfb; background: #16214a; }
            th, td { border-color: #54618c; }
          }
        </style>
        <header><h1>Restore drills verify recovery on an isolated host</h1>
          <p>Rebuild the database from the latest backup and record how long it takes to pass the checksum checks.</p>
        </header>
        <section><h2>Drill sequence</h2><table>
          <tr><th>Step</th><th>Evidence</th></tr>
          <tr><td>Seed an isolated restore</td><td>Clean host and backup timestamp</td></tr>
          <tr><td>Replay the backup</td><td>Checksums match the source</td></tr>
          <tr><td>Record recovery time</td><td>Target under one hour</td></tr>
        </table></section>`,
    });
    if (path.endsWith('/workbenches/checklist')) return json({
      workbench: { ...drill, id: 'checklist', title: 'On-call checklist', decisionEntries: [] }, html: '<h1>On-call checklist</h1>',
    });
    if (path.endsWith('/team-members')) return json({ teamMembers: [{
      id: 'operations-warden', title: 'Operations warden', revision: '1', kind: 'manager',
      descriptor: { title: 'Operations warden', charter: 'Check restoration evidence.', cadence: { report: 'weekly' },
        budget: { tokensPerWeek: 100 }, attributes: {} }, activation: null,
    }] });
    if (path.includes('/team-members/')) {
      if (path.endsWith('/budget')) return json({ poolTokens: 100, teamMembers: [] });
      if (path.endsWith('/reports') || path.endsWith('/ratings') || path.endsWith('/items')) return json([]);
      if (path.endsWith('/sheet')) return json(null);
    }
    if (path.endsWith('/usage/cockpit')) return json({ workspaceId: workspace.id, clis: [], cost: null });
    if (path.endsWith('/cli/quota')) return json({ at: stamp, ttlSeconds: 600, snapshots: [] });
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path.endsWith('/pending')) return json({ pending: [] });
    if (path.includes('/tasks/archive')) return json({ items: [], total: 0 });
    if (referenceFixtures && path.endsWith('/deploy/lanes')) return json({ lanes: [] });
    if (referenceFixtures && path.endsWith('/orchestrator-chat')) {
      if (route.request().method() === 'POST') {
        const payload = route.request().postDataJSON() as { text: string };
        sentReferences.push({ id: 'sent-reference', role: 'user', ts: '2026-12-01T10:01:00Z', text: payload.text });
        return json({ project: project.displayName,
          reply: { id: 'reference-reply', role: 'orchestrator', ts: '2026-12-01T10:01:02Z', text: 'I can review the linked plan.' } });
      }
      const mention = '[REC-W8](#/projects/PROJ-900/graph?focus=document%3Arestore-drills&mention=1)';
      return json({ contextKey: 'project:PROJ-900', project: project.displayName, executionReadiness: { ready: true },
        turns: [{ id: 'existing-reference', role: 'user', ts: stamp, text: `Can you review ${mention}?` }, ...sentReferences] });
    }
    function boardCard(id: string, key: string, title: string, state: string, entryPath?: string) {
      return {
        id, taskKey: `${project.storageLocation}::${id}`, key, title, state, createdAt: stamp, lastActivity: stamp,
        projectName: project.displayName, watchPath: project.storageLocation, tags: [], commits: [],
        folderPath: `${project.storageLocation}/${state}/${id}`, summary: title + '.',
        ...(entryPath ? { dossier: { path: entryPath } } : {}),
      };
    }
    if (path.endsWith('/board') || path.endsWith('/grouped')) return json({
      backlog: [], preparation: [], orchestratorPrep: [],
      ready: referenceFixtures ? [
        boardCard('restore-a', 'REC-24', 'Seed an isolated restore', '2-ready', drill.entryPath),
        boardCard('backup-a', 'REC-65', 'Check the backup age', '2-ready'),
        boardCard('restore-b', 'REC-31', 'Replay the backup', '2-ready', drill.entryPath),
      ] : [],
      progress: referenceFixtures ? [
        boardCard('restore-c', 'REC-43', 'Record recovery time', '3-progress', drill.entryPath),
      ] : [],
      failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
    });
    if (!path.endsWith('/focus-graph')) return route.continue();
    const query = url.searchParams;
    if (referenceFixtures && query.get('mentions') === 'true') {
      const search = (query.get('q') ?? '').toLowerCase();
      return json({ ...panelResponse(project.displayName, plan, query), focus: null, edges: [],
        nodes: nodes.filter(item => [plan, goal, decision, report, draft].includes(item.id)
          && [item.title, item.key].some(value => value?.toLowerCase().includes(search))) });
    }
    if (query.get('focus') === 'card:missing') return route.fulfill({ status: 404, json: { error: 'Missing' } });
    const center = query.get('focus') ?? plan;
    if (query.get('lineage') === 'true' || query.has('relations')) return json(panelResponse(project.displayName, center, query));
    const metric = query.get('metric') ?? 'none';
    const types = query.get('types')?.split(',');
    const rows = (rings[center] ?? [[center]]).slice(0, Number(query.get('depth') ?? 2) + 1);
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

test('relation groups and embedded item links on document, decision, planned card, goal and team member pages', async ({ page }) => {
  await mockStudio(page);
  await page.goto('/#/projects/recovery/workbenches/restore-drills');
  const panel = page.getByTestId('related-panel');
  const lineage = page.getByTestId('page-lineage');
  const group = (name: string) => panel.getByRole('region', { name, exact: true });
  for (const name of ['Goals it contributes to', 'Owner', 'Contributors', 'Decisions', 'Planned cards',
    'Cards by lane', 'Reports that measure its goals', 'Related documents']) {
    await expect(group(name)).toBeVisible();
  }
  await expect(lineage).toContainText('North Star');
  await lineage.getByLabel('1 other parents of Restore drills').press('Enter');
  await expect(lineage.getByRole('link', { name: /Restore in under one hour/ })).toBeVisible();
  await group('Decisions').getByRole('link', { name: /Rehearse from a clean host/ }).click();
  await expect(page).toHaveURL(/workbenches\/restore-drills\/items\/decision%3A/);
  await expect(group('Goals used as criteria')).toBeVisible();
  await expect(group('Cards by lane')).toBeVisible();
  await page.reload();
  await expect(group('Document')).toBeVisible();
  await lineage.getByRole('link', { name: /Restore drills/ }).click();
  await group('Planned cards').getByRole('link', { name: /Rehearse rollback/ }).click();
  await expect(page).toHaveURL(/workbenches\/restore-drills\/items\/planned%3A/);
  await expect(panel.getByRole('heading', { name: 'Why this card' })).toBeVisible();
  await lineage.getByRole('link', { name: /The service stays recoverable/ }).click();
  for (const name of ['Contributing documents', 'Decisions using it as a criterion', 'Reports that measure it', 'Owner', 'Contributors']) {
    await expect(group(name)).toBeVisible();
  }
  await expect(group('Contributing documents')).toContainText('2 of 4 cards completed');
  await group('Owner').getByRole('link', { name: 'Operations warden' }).click();
  for (const name of ['Goals owned', 'Waiting for me', 'Last report', 'Cards opened in 30 days']) {
    await expect(group(name)).toBeVisible();
  }
  await expect(group('Goals contributed to')).toHaveCount(0);
  await group('Waiting for me').getByRole('link', { name: 'Show waiting for me in graph' }).click();
  await expect(page).toHaveURL(/focus=teamMember%3Aoperations-warden.*relations=awaits\+confirmation/);
  await expect(page.getByTestId('graph-current')).toHaveText('Operations warden');
  await page.goto('/#/projects/recovery/workbenches/checklist');
  await expect(lineage).toContainText('On-call checklist');
  await expect(panel).toHaveCount(0);
});

for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
  test(`related page evidence at ${viewport.width}px`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport);
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    const [watch] = await api<{ name: string; path: string }[]>('/api/watch-paths');
    const title = 'Seed an isolated restore';
    const job = await createJob({ title, watchPath: watch.path, fixture: false,
      promptMarkdown: '## Restore from isolation\n\nSeed a clean database from the latest backup. Validate the recovery time and record the checksum.' });
    const results = process.env.JOB_RESULTS_DIR ?? testInfo.outputDir;
    mkdirSync(results, { recursive: true });

    async function capture(name: string, pageToCapture = page) {
      const rail = pageToCapture.getByTestId('related-panel');
      await expect(rail).toBeVisible();
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(pageToCapture, theme);
        await expect(pageToCapture.getByTestId('error-dialog-overlay')).toHaveCount(0);
        if (viewport.width === 390) {
          const content = pageToCapture.locator('app-related-layout .page-content').first();
          const [contentBox, railBox] = await Promise.all([content.boundingBox(), rail.boundingBox()]);
          expect(railBox!.y).toBeGreaterThanOrEqual(contentBox!.y + contentBox!.height - 1);
          await rail.evaluate(element => element.scrollIntoView({ block: 'start' }));
        }
        await pageToCapture.screenshot({ animations: 'disabled', path: join(results, `related-${name}-${viewport.width}-${theme}.png`) });
      }
      expect(await pageToCapture.evaluate(() => document.documentElement.scrollWidth)).toBe(viewport.width);
    }

    try {
      await page.route('**/focus-graph?**', route => {
        const url = new URL(route.request().url());
        if (!url.searchParams.has('lineage')) return route.continue();
        const response = panelResponse(watch.name, card1, url.searchParams);
        const focus = url.searchParams.get('focus');
        const rename = (node: GraphNode) => node.id === card1 ? { ...node, id: focus, key: focus?.slice(5), title } : node;
        return route.fulfill({ json: { ...response, focus, nodes: response.nodes.map(rename),
          edges: response.edges.map(link => ({ ...link, from: link.from === card1 ? focus : link.from,
            to: link.to === card1 ? focus : link.to })),
          lineage: response.lineage.map(step => ({ ...step, node: rename(step.node) })) } });
      });
      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watch.path)}`);
      const rail = page.getByTestId('related-panel');
      for (const name of ['Depends on', 'Unblocks', 'Changes this document'])
        await expect(rail.getByRole('region', { name, exact: true })).toBeVisible();
      await capture('card');
      const mockPage = await page.context().newPage();
      try {
        await mockPage.setViewportSize(viewport);
        mockPage.on('pageerror', error => {
          // Playwright's serviceWorkers: 'block' script runs in the sandboxed artifact iframe.
          if (error.name === 'SecurityError'
            && error.message === "Failed to read the 'serviceWorker' property from 'Navigator': Service worker is disabled because the context is sandboxed and lacks the 'allow-same-origin' flag.") return;
          errors.push(error.message);
        });
        await mockStudio(mockPage);
        await mockPage.goto('/#/projects/recovery/workbenches/restore-drills');
        await capture('document', mockPage);
        await mockPage.goto('/#/workspace/team/goals%3APROJ-900?workspace=ws-recovery&focus=REC-G1');
        await capture('goal', mockPage);
      } finally {
        await mockPage.close();
      }
      expect(errors).toEqual([]);
    } finally {
      await api(`/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watch.path)}`, { method: 'DELETE' });
    }
  });
}

for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`board references and chat picker at ${viewport.width}px in ${theme}`, async ({ page }, testInfo) => {
      await page.setViewportSize(viewport);
      await mockStudio(page, true);
      await page.addInitScript(() => localStorage.setItem('atp.studio.openProjectChatOnEntry.v1', '0'));
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      let previews = 0;
      page.on('request', request => {
        const url = new URL(request.url());
        if (url.pathname.endsWith('/focus-graph') && url.searchParams.get('focus') === plan) previews++;
      });
      const evidence = process.env['JOB_RESULTS_DIR'] ?? testInfo.outputPath('references');
      mkdirSync(evidence, { recursive: true });
      const capture = (name: string) => page.screenshot({ path: join(evidence, `${name}-${viewport.width}-${theme}.png`) });

      await page.goto('/#/projects/recovery/board');
      await setTheme(page, theme);
      const board = page.getByTestId('studio-board');
      const laneSelect = page.getByRole('combobox', { name: 'Board lane' });
      if (viewport.width === 390) await laneSelect.selectOption('2-ready');
      const card = (title: string) => board.getByTestId('task-card').filter({ has: page.getByTestId('task-card-open').filter({ hasText: title }) });
      const first = card('Seed an isolated restore');
      const second = card('Replay the backup');
      const unrelated = card('Check the backup age');
      const chip = first.getByTestId('task-card-dossier-link');

      await first.getByTestId('task-card-summary').click();
      await expect(first).toHaveAttribute('data-document-highlight', 'match');
      await expect(second).toHaveAttribute('data-document-highlight', 'match');
      await expect(unrelated).toHaveAttribute('data-document-highlight', 'dimmed');
      if (viewport.width > 390) await expect(card('Record recovery time')).toHaveAttribute('data-document-highlight', 'match');
      const summary = page.getByTestId('board-document-summary');
      await expect(summary).toContainText('3 cards here');
      await expect(summary).toContainText('2 Ready');
      await expect(summary).toContainText('1 In Progress');
      await expect(summary).toContainText('Operations warden');
      await expect(summary).toContainText('The service stays recoverable');
      await capture('board-document-highlight');
      await chip.click();
      await expect(summary).toBeHidden();
      await chip.click();
      await expect(chip).toHaveAttribute('aria-pressed', 'true');
      await page.keyboard.press('Escape');
      await expect(summary).toBeHidden();

      const chatToggle = page.getByTestId('studio-titlebar-chat');
      if (await chatToggle.isVisible()) await chatToggle.click();
      else {
        await page.getByRole('button', { name: 'More navigation' }).click();
        await page.getByRole('menuitem', { name: 'Project chat' }).click();
      }
      const sheet = page.getByTestId('orch-side-sheet');
      const conversation = sheet.getByTestId('orchestrator-conversation');
      const persisted = conversation.getByTestId('graph-mention-chip');
      await expect(persisted).toHaveText('REC-W8');
      await persisted.focus();
      const preview = page.getByTestId('graph-reference-preview');
      await expect(preview).toContainText('Restore drills');
      await expect(preview).toContainText('Plan · In delivery');
      await expect(preview).toContainText('Operations warden');
      await expect(preview).toContainText('The service stays recoverable');
      await expect(preview).toContainText('Planned cards2');
      await expect(preview).toContainText('Cards done2 of 4');
      await expect(preview).toContainText('0 open · 1 assumed');
      await expect(preview).toContainText('Dec 1, 2026');
      expect(previews).toBe(1);
      await capture('chat-reference-preview');

      const editor = sheet.getByTestId('chat-input');
      const picker = page.getByTestId('graph-mention-picker');
      await editor.fill('#');
      await expect(picker.getByRole('group', { name: 'Planned card' })).toContainText('Rehearse rollback');
      await expect(picker.getByRole('group', { name: 'Decision', exact: true })).toContainText('Rehearse from a clean host');
      await capture('chat-reference-picker');
      await editor.fill('Review #recoverable');
      await expect(picker.getByRole('option')).toHaveCount(1);
      await expect(picker.getByRole('option')).toContainText('REC-G1');
      await editor.fill('Review #REC-W8');
      await expect(picker.getByRole('option')).toHaveText('Restore drillsREC-W8');
      await editor.press('Enter');
      await expect(picker).toBeHidden();
      await expect(editor).toHaveValue(/^Review \[REC-W8\]\(#\/projects\/PROJ-900\/graph\?/);
      const drafted = sheet.getByTestId('graph-mention-chip').filter({ hasText: 'REC-W8' }).last();
      await expect(drafted).toHaveAttribute('href', /\/workbenches\/restore-drills$/);
      await drafted.hover();
      await expect(preview).toContainText('Restore drills');
      expect(previews).toBe(1);
      const submitted = page.waitForRequest(request => request.method() === 'POST' && request.url().endsWith('/orchestrator-chat'));
      await editor.press('Control+Enter');
      expect((await submitted).postDataJSON().text).toContain('mention=1');
      await expect(conversation.getByTestId('graph-mention-chip')).toHaveCount(2);
      expect(errors).toEqual([]);
    });
  }
}

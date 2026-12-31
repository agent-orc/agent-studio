import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { measurePanels, report, type Scan } from './panel-layout';
import { expect, test, type Page } from '@playwright/test';
import { chooseFullStudio, mockBackend } from '../helpers/mobile-phone';
import { mockConnectedHub } from '../helpers/mocked-shell';

test.use({ reducedMotion: 'reduce', trace: 'off', video: 'off' });

async function mockPages(page: Page) {
  await chooseFullStudio(page);
  const boot = await mockBackend(page);
  await mockConnectedHub(page);
  await page.route('**/api/v1/studio/board**', route => route.fulfill({ json: {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
  } }));
  await page.route('**/api/workspaces/*/team-members', route => route.fulfill({ json: { teamMembers: [] } }));
  await page.route('**/api/projects/*/goals', route => route.fulfill({ json: { items: [], invalid: [], count: 0 } }));
  await page.route('**/api/admin/board-source', route => route.fulfill({ status: 404 }));
  await page.route('**/api/admin/git-telemetry', route => route.fulfill({ status: 404 }));
  const integrity = { state: 'verified', verifiedThrough: 0, alert: false };
  const responses: Record<string, unknown> = {
    '/api/settings/standards': { version: 1, settings: [] },
    '/api/auth/iam/operator-kill-switch': { kills: [], drills: [] },
    '/api/auth/audit/backups': { entries: [], integrity },
    '/api/auth/audit/operator-activity': { operatorAgents: [], forwarding: { configured: false, alert: false }, entries: [], integrity },
    '/api/cli/quota/caps': { defaultCapPct: 95, caps: {} },
    '/api/cli/quota/wait-policy': { enabled: true, thresholdMinutes: 30 },
    '/api/v1/management/backups': { state: 'ok', warnings: [], backups: [], running: false, offHost: {} },
    '/api/cli/model-routing/policy': { economyMode: false, version: 'v1', tiers: [] },
    '/api/admin/prompts/coverage': { items: [], totalSites: 0, coveredSites: 0, pendingSites: 0 },
    '/api/usage/cockpit': { clis: [], slots: [], runs: [], cost: null, sources: {} },
    '/api/workbenches': { items: [], count: 0, projects: [] },
    '/api/deploy/matrix': { projects: [] },
    '/api/operations/deploy-records': { items: [], total: 0, offset: 0, limit: 25 },
    '/api/admin/instructions': { items: [], owners: [], history: { state: 'unavailable', releasesKnown: false } },
    '/api/admin/prompts': { items: [] },
    '/api/auth/iam': { roles: [], permissions: [], users: [], groups: [], serviceAccounts: [], bindings: [], invitations: [], iamVersion: 1 },
    '/api/model-selection/policy': { version: 1, consumers: {}, migration: { inheritedSteps: 0, explicitSteps: 0, projects: 0, applied: true } },
    '/api/model-selection/effective': { routes: [] },
    '/api/model-selection/events': { events: [], nextCursor: null },
  };
  await page.route(url => Object.hasOwn(responses, url.pathname), route =>
    route.fulfill({ json: responses[new URL(route.request().url()).pathname] }));
  await page.route('**/api/projects/*/wiki/recent**', route => route.fulfill({ json: { exists: true, edits: [] } }));
  await page.route('**/api/projects/*/cycle-time?**', route => route.fulfill({ json: {
    tasks: [], aggregates: [], integrationOutcomes: [], transitions: {}, coverage: { tasksInWindow: 0 },
  } }));
  await page.route('**/api/projects/*/design-walks', route => route.fulfill({ json: { walks: [] } }));
  await page.route('**/api/workspaces/*/team-members/brief?**', route => route.fulfill({ json: {
    team: { state: 'standing-still', reason: 'no-members', canRenew: false, members: 0, workingMembers: 0 },
    goals: [], members: [], activity: [], today: 0, proposalsOpen: 0, week: { used: 0, limit: 0 }, next: [],
  } }));
  return boot;
}

// The sidebar supplies the page inventory and area membership. A new item
// must render its own content before it can join the baseline.
const ready: Record<string, string> = {
  taskboard: 'studio-board', chat: 'chat-view', workspaces: 'work-workspaces',
  overview: 'work-overview', journal: 'journal', projects: 'work-projects', goals: 'workspace-goals',
  decisions: 'decisions-area', progress: 'progress-story', benchmark: 'bench-board',
  documents: 'document-board', wiki: 'workspace-wiki', team: 'team-page', instructions: 'prompt-admin-panel',
  development: 'run-development', delivery: 'run-delivery', operations: 'run-operations', insights: 'workspace-journeys',
  users: 'access-area', installation: 'installation-overview', settings: 'settings-overview',
  'style-system': 'style-icons',
};

test('DR-29 panel layout', async ({ page }, info) => {
  const started = performance.now();
  const boot = await mockPages(page);
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto('/#/overview');
  await expect(page.getByTestId('work-overview')).toBeVisible();
  const items = await page.locator('[data-nav-item]').evaluateAll(nodes => nodes.map(node => ({
    page: node.getAttribute('data-nav-item')!,
    area: node.closest('[role="group"]')!.getAttribute('aria-labelledby')!.replace(/^studio-nav-group-/, ''),
  })));
  const scans: Scan[] = [];
  const main = page.getByTestId('studio-main');
  expect(items.map(item => item.page)).toEqual(expect.arrayContaining(
    Object.keys(ready).filter(name => name !== 'workspaces'),
  ));
  for (const item of items) {
    const nav = page.getByTestId('studio-nav-' + item.page);
    await nav.click();
    await expect(nav).toHaveAttribute('aria-current', 'page');
    expect(ready[item.page], 'DR-29 ' + item.page + ' needs a readiness marker').toBeTruthy();
    await expect(main.getByTestId(ready[item.page]).first()).toBeVisible({ timeout: 5000 });
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 900 });
      await page.evaluate(async () => {
        await document.fonts.ready;
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      });
      const fullSurface = ['taskboard', 'documents', 'chat'].includes(item.page);
      const scan = await main.evaluate(measurePanels, fullSurface);
      scans.push({ ...item, width, ...scan });
    }
    expect(await page.getByTestId('error-dialog-overlay').allTextContents(), item.page).toEqual([]);
    await page.setViewportSize({ width: 1280, height: 900 });
  }
  expect(boot.errors).toEqual([]);
  const baseline = JSON.parse(readFileSync(join(__dirname, 'panel-layout-baseline.json'), 'utf8'));
  const result = report(scans, baseline);
  const elapsedMs = Math.round(performance.now() - started);
  const output = JSON.stringify({ elapsedMs, ...result }, null, 2);
  const directory = process.env.JOB_RESULTS_DIR ?? info.outputDir;
  mkdirSync(directory, { recursive: true });
  writeFileSync(join(directory, 'panel-layout.json'), output + '\n');
  console.log(output);
  expect(result.added, 'New DR-29 findings').toEqual([]);
  expect(elapsedMs, 'DR-29 browser scan duration in ms').toBeLessThan(60_000);
});

test('DR-29 detects a shifted table panel under a fixed page heading', async ({ page }) => {
  await page.setContent(`
    <style>
      main { background: #eee; padding-left: 24px; }
      section { background: white; }
    </style>
    <main><h1>Projects</h1><section><table><tr><td>Studio</td></tr></table></section></main>`);
  const main = page.locator('main');
  const reference = { area: 'work', page: 'overview', width: 1280, ...await main.evaluate(measurePanels) };
  await page.locator('section').evaluate(panel => panel.style.marginLeft = '16px');
  const shifted = { ...reference, page: 'projects', ...await main.evaluate(measurePanels) };
  expect(report([reference, shifted], {}).added).toEqual([
    'DR-29 work/projects@1280 left edge 40px differs from overview 24px',
  ]);
});

test('DR-29 matches the same left edge fault after the reference page changes', () => {
  const reference = { area: 'work', page: 'overview', width: 1280, left: 24, findings: [] };
  const shifted = { ...reference, page: 'projects', left: 40 };
  const baseline = { 'work/projects@1280': ['left edge'] };
  expect(report([reference, shifted], baseline).added).toEqual([]);
  const result = report([{ ...reference, page: 'journal', left: 25 }, shifted], baseline);
  expect(result.added).toEqual([]);
  expect(result.known).toEqual(['DR-29 work/projects@1280 left edge 40px differs from journal 25px']);
  expect(result.stale).toEqual([]);
  const moved = report([reference, shifted], { 'context/projects@1280': ['left edge'] });
  expect(moved.added).toEqual(['DR-29 work/projects@1280 left edge 40px differs from overview 24px']);
  expect(moved.stale).toEqual(['DR-29 context/projects@1280 left edge']);
});

test('DR-29 lists resolved findings and removed pages for baseline cleanup', () => {
  const scan = { area: 'work', page: 'projects', width: 1280, left: 24, findings: ['on canvas table#projects'] };
  const result = report([scan], {
    'work/projects@1280': ['on canvas table#projects', 'left edge'],
    'work/removed@390': ['on canvas ul#tasks'],
  });
  expect(result.stale).toEqual(['DR-29 work/projects@1280 left edge', 'DR-29 work/removed@390 on canvas ul#tasks']);
});

test('DR-29 reports each browser fault once and accepts the corrected page', async ({ page }) => {
  await page.setContent(`
    <style>
      main { background: #eee; padding-left: 20px; }
      section { position: relative; background: white; width: 200px; height: 200px; }
      button { position: absolute; right: 0; top: 0; }
      img { display: block; width: 100px; height: 160px; }
      main.broken { padding-left: 40px; }
      .broken button { right: -5px; }
      .broken img { height: 161px; }
    </style>
    <main>
      <section id="data"><table id="projects"><tr><td>Project</td></tr></table>
        <ul id="tasks"><li>Review</li></ul><canvas id="trend" width="100" height="50"></canvas></section>
      <section id="profile">Ada<img id="portrait" alt="Ada"><button id="save">Save</button></section>
    </main>`);
  const root = page.locator('main');
  const clean = await root.evaluate(measurePanels);
  expect(clean.findings).toEqual([]);
  const reference = { page: 'team', area: 'context', width: 1280, ...clean };
  await root.evaluate(main => {
    main.classList.add('broken');
    main.querySelector('#data')!.replaceWith(...main.querySelector('#data')!.children);
  });
  const broken = { ...reference, page: 'new-page', ...await root.evaluate(measurePanels) };
  const faults = report([reference, broken], {});
  expect(faults.added).toEqual([
    'DR-29 context/new-page@1280 on canvas table#projects',
    'DR-29 context/new-page@1280 on canvas ul#tasks',
    'DR-29 context/new-page@1280 on canvas canvas#trend',
    'DR-29 context/new-page@1280 picture over 40% img#portrait in section#profile',
    'DR-29 context/new-page@1280 outside panel button#save in section#profile',
    'DR-29 context/new-page@1280 left edge 40px differs from team 20px',
  ]);
  expect(await root.evaluate(measurePanels, true)).toEqual({
    left: null, findings: broken.findings.slice(3),
  });
  await root.evaluate(main => {
    main.classList.remove('broken');
    const data = document.createElement('section');
    data.append(...main.querySelectorAll('table,ul,canvas'));
    main.prepend(data);
  });
  expect(await root.evaluate(measurePanels)).toEqual(clean);
  expect(report([reference, { ...reference, page: 'new-page' }], {}).added).toEqual([]);
  expect(report([broken], { 'context/new-page@1280': [broken.findings[0]] }).added).toHaveLength(4);
});

import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5023: the Run pages Development, Delivery and Operations from prototype
 * Increment 3 on the isolated demo stack (`npm run e2e` selects the demo
 * profile for this file). Every tab has its own hash route, the sidebar items
 * open the first tab, the views they opened before stay further tabs with
 * their old routes, and a prototype part without a data source names the
 * missing source. The tabs are captured in both themes at 1440 and 390 px
 * beside the matching prototype view from docs/design. File names end in the
 * area so the visual review matches them to its reference (routes.json).
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5023'), 'increment3-run-area');
const PROTOTYPE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'prototype-inc3', 'index.html');
const PROJECT = 'PROJ-001';

const TABS = [
  { area: 'development', view: 'overview', hash: '#/development', ready: 'run-development' },
  { area: 'development', view: 'completed', hash: '#/development/completed', ready: 'run-development-completed' },
  { area: 'development', view: 'hosts', hash: '#/development/hosts', ready: 'run-hosts' },
  { area: 'development', view: 'usage', hash: '#/development/usage', ready: 'run-usage' },
  { area: 'delivery', view: 'environments', hash: '#/delivery', ready: 'run-delivery' },
  { area: 'delivery', view: 'flow', hash: '#/delivery/flow', ready: 'run-delivery' },
  { area: 'delivery', view: 'history', hash: '#/delivery/history', ready: 'run-delivery' },
  { area: 'operations', view: 'overview', hash: '#/operations', ready: 'run-operations-tiles' },
  { area: 'operations', view: 'monitoring', hash: '#/operations/monitoring', ready: 'run-operations-monitoring' },
  { area: 'operations', view: 'backups', hash: '#/operations/backups', ready: 'run-operations-backups' },
] as const;

const PROTOTYPE_VIEWS = ['development', 'delivery', 'operations'] as const;
const WIDTHS = [1440, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/overview');
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
});

const hash = (page: Page) => new URL(page.url()).hash;

/** Click a sidebar item; below 820 px the sidebar is a drawer, opened first. */
async function nav(page: Page, item: string): Promise<void> {
  const entry = page.getByTestId(`studio-nav-${item}`);
  if (!(await entry.isVisible())) await page.getByTestId('studio-nav-menu').click();
  await entry.click();
  await expect(page.getByTestId(`studio-nav-${item}`)).toHaveAttribute('aria-current', 'page');
}

async function settle(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  await expect(page.locator('[role="status"]').filter({ hasText: /^Loading/ })).toHaveCount(0, { timeout: 30_000 });
  await page.waitForTimeout(400);
}

test('every Run tab opens from its own hash route under its sidebar item', async ({ page }) => {
  for (const tab of TABS) {
    await page.goto(`/${tab.hash}`);
    await expect(page.getByTestId(tab.ready)).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId(`studio-nav-${tab.area}`)).toHaveAttribute('aria-current', 'page');
    await expect(page.getByTestId(`studio-view-tab-${tab.view}`)).toHaveAttribute('aria-selected', 'true');
    expect(hash(page)).toBe(tab.hash);
  }
});

test('the sidebar opens the first tab and the view tabs write their routes', async ({ page }) => {
  await nav(page, 'development');
  await expect(page.getByTestId('run-development')).toHaveAttribute('data-view', 'overview');
  expect(hash(page)).toBe('#/development');
  await page.getByTestId('studio-view-tab-completed').click();
  await expect.poll(() => hash(page)).toBe('#/development/completed');
  await page.getByTestId('studio-view-tab-hosts').click();
  await expect.poll(() => hash(page)).toBe('#/development/hosts');
  await page.goBack();
  await expect.poll(() => hash(page)).toBe('#/development/completed');
  await expect(page.getByTestId('run-development-completed')).toBeVisible();

  await nav(page, 'delivery');
  expect(hash(page)).toBe('#/delivery');
  await page.getByTestId('studio-view-tab-history').click();
  await expect.poll(() => hash(page)).toBe('#/delivery/history');

  await nav(page, 'operations');
  expect(hash(page)).toBe('#/operations');
  await page.getByTestId('studio-view-tab-backups').click();
  await expect.poll(() => hash(page)).toBe('#/operations/backups');
  // Topology is the Structure view with its own route.
  await page.getByTestId('studio-view-tab-structure').click();
  await expect.poll(() => hash(page)).toBe('#/workspace/operations/structure');
  await expect(page.getByTestId('studio-nav-operations')).toHaveAttribute('aria-current', 'page');
});

test('the old deploy and operations routes still open their views', async ({ page }) => {
  for (const [route, item, ready] of [
    ['#/workspace/deployments', 'delivery', 'deployment-dashboard'],
    [`#/projects/${PROJECT}/deploy`, 'delivery', 'project-deploy-area'],
    [`#/projects/${PROJECT}/operations`, 'operations', 'project-operations-area'],
    [`#/projects/${PROJECT}/integration`, 'development', 'studio-view-title'],
  ] as const) {
    await page.goto(`/${route}`);
    await expect(page.getByTestId(ready)).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId(`studio-nav-${item}`)).toHaveAttribute('aria-current', 'page');
  }
  await page.goto('/#/workspace/operations/structure');
  await expect(page.getByTestId('studio-view-title')).toContainText('Structure', { timeout: 30_000 });
});

test('Development counts what the board shows and names the sources it lacks', async ({ page }) => {
  await page.goto('/#/development');
  await expect(page.getByTestId('run-development-kpis')).toBeVisible({ timeout: 30_000 });
  await settle(page);
  const progress = Number(await page.getByTestId('run-kpi-progress-value').innerText());
  const autoReview = Number((await page.getByTestId('run-kpi-progress').innerText()).match(/(\d+) more in/)?.[1]);
  await expect(page.getByTestId('run-running-row')).toHaveCount(progress + autoReview);
  const ready = Number(await page.getByTestId('run-kpi-ready-value').innerText());
  await expect(page.getByTestId('run-ready-row')).toHaveCount(Math.min(ready, 8));
  await expect(page.getByTestId('run-missing-item').first()).toBeVisible();

  for (const route of ['#/delivery', '#/operations']) {
    await page.goto(`/${route}`);
    await expect(page.getByTestId('run-missing-item').first()).toBeVisible({ timeout: 30_000 });
  }
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the Run pages in ${theme} at ${width} px beside the prototype`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      await setTheme(page, theme);

      for (const tab of TABS) {
        await page.goto(`/${tab.hash}`);
        await expect(page.getByTestId(tab.ready)).toBeVisible({ timeout: 30_000 });
        await settle(page);
        await page.screenshot({ path: resolve(RESULTS, `${tab.view}-${tab.area}-after-${width}-${theme}.png`) });
      }

      const prototype = await page.context().newPage();
      await prototype.setViewportSize({ width, height });
      for (const view of PROTOTYPE_VIEWS) {
        await prototype.goto(`${pathToFileURL(PROTOTYPE).href}#${view}`);
        await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
        await prototype.waitForTimeout(300);
        await prototype.screenshot({ path: resolve(RESULTS, `prototype-${view}-${width}-${theme}.png`) });
      }
      await prototype.close();
    });
  }
}

/**
 * The demo stack records no deploy, no installation and no execution host, so
 * these tabs show their empty states above. This capture stubs the three
 * reads with records shaped like the backend's to review the filled layout;
 * its files are marked `--mocked` and are not evidence of real data.
 */
const SHA = (digit: string) => digit.repeat(40);
const MOCK_RECORDS = {
  total: 2, offset: 0, limit: 25, items: [
    { id: 'deploy-2', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T11:33:00Z', fromCommit: SHA('a'), toCommit: SHA('b'),
      version: '0.9.6', outcome: 'succeeded', outageSeconds: 47, cardsShipped: ['DEMO-1', 'DEMO-2'], note: 'Mocked record for layout review',
      steps: [
        { name: 'Build', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T10:39:00Z', outcome: 'succeeded' },
        { name: 'Full verification', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T10:47:00Z', outcome: 'failed' },
        { name: 'Decision', startedAtUtc: '2026-12-13T10:47:00Z', endedAtUtc: '2026-12-13T10:49:30Z', outcome: 'succeeded' },
        { name: 'Switch', startedAtUtc: '2026-12-13T10:51:43Z', endedAtUtc: '2026-12-13T10:52:30Z', outcome: 'succeeded' },
        { name: 'Review hosts', startedAtUtc: '2026-12-13T10:53:00Z', endedAtUtc: '2026-12-13T11:33:00Z', outcome: 'succeeded' },
      ] },
    { id: 'deploy-1', startedAtUtc: '2026-12-10T20:00:00Z', endedAtUtc: '2026-12-10T20:55:00Z', fromCommit: null, toCommit: SHA('a'),
      version: '0.9.5', outcome: 'rolled-back', outageSeconds: 61, cardsShipped: [], note: null, steps: [] },
  ],
};
const loc = (hostId: string, containerName: string | null = null) => ({ hostId, machineId: hostId, kind: 'vm', machineVirtualization: null, containerName });
const stamp = { observedAt: '2026-12-14T10:00:00Z' };
const MOCK_EXECUTION = {
  sampledAt: '2026-12-14T10:00:00Z', asOf: '2026-12-14T10:00:00Z', stepSeconds: 60, windowSeconds: 3600,
  frames: [{ at: '2026-12-14T10:00:00Z', capacityAvailable: true, capacityTruncated: false, containerCpu: [],
    hostCpu: [{ location: loc('runner-01'), wholeHostPercent: 38, logicalCores: 8, sample: stamp }],
    roleSlots: [
      { location: loc('runner-01'), executorId: 'c1', instanceId: 'i1', name: 'coding', role: 'coding', advertised: { slots: 9, sample: stamp }, occupied: { slots: 1, sample: stamp } },
      { location: loc('runner-01', 'review-1'), executorId: 'r1', instanceId: 'i2', name: 'review-1', role: 'review', advertised: { slots: 3, sample: stamp }, occupied: { slots: 0, sample: stamp } },
    ] }],
  currentWorkloads: { sample: stamp, incomplete: false, bindings: [
    { lease: { kind: 'coding', attemptId: 'a1', cardKey: 'DEMO-3', projectId: PROJECT, executorId: 'c1', instanceId: 'i1', acquiredAt: '', expiresAt: '' }, location: loc('runner-01'), sample: stamp },
  ] },
};

test('captures the filled Delivery and Hosts layouts with stubbed records (mocked)', async ({ page }) => {
  await page.route('**/api/operations/deploy-records**', route => route.fulfill({ json: MOCK_RECORDS }));
  await page.route('**/api/v1/operations/structure/execution', route => route.fulfill({ json: MOCK_EXECUTION }));
  for (const theme of THEMES) {
    await setTheme(page, theme);
    for (const [route, ready, name] of [
      ['#/delivery', 'run-delivery', 'environments-delivery'],
      ['#/delivery/flow', 'run-deploy-flow', 'flow-delivery'],
      ['#/delivery/history', 'run-delivery-history', 'history-delivery'],
      ['#/development/hosts', 'run-host-row', 'hosts-development'],
    ] as const) {
      await page.goto(`/${route}`);
      await expect(page.getByTestId(ready)).toBeVisible({ timeout: 30_000 });
      await settle(page);
      await page.screenshot({ path: resolve(RESULTS, `${name}-1440-${theme}--mocked.png`) });
    }
    await expect(page.getByTestId('run-executor-row')).toHaveCount(2);
  }
  await page.goto('/#/delivery/flow');
  await expect(page.getByTestId('run-deploy-step-duration')).toHaveText(['6 min', '14 min', '2.5 min', '47 s', '40 min']);
});

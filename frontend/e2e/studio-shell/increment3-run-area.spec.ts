import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTheme, type Theme } from '../helpers/theme';
import { securityPostureFixture } from '../../src/app/features/project-detail/testing/security-posture-fixtures';

/** Increment 3 Run pages on Studio's isolated demo stack. */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5092'), 'increment3-run-area');
const PROTOTYPE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'prototype-inc3', 'index.html');
const PROJECT = 'PROJ-001';

const TABS = [
  { area: 'development', view: 'overview', hash: '#/development', ready: 'run-development' },
  { area: 'development', view: 'completed', hash: '#/development/completed', ready: 'run-development-completed' },
  { area: 'development', view: 'hosts', hash: '#/development/hosts', ready: 'run-hosts' },
  { area: 'development', view: 'usage', hash: '#/development/usage', ready: 'run-usage' },
  { area: 'development', view: 'security', hash: '#/development/security', ready: 'run-security' },
  { area: 'delivery', view: 'environments', hash: '#/delivery', ready: 'run-delivery' },
  { area: 'delivery', view: 'flow', hash: '#/delivery/flow', ready: 'run-delivery' },
  { area: 'delivery', view: 'history', hash: '#/delivery/history', ready: 'run-delivery' },
  { area: 'delivery', view: 'studio-version', hash: '#/delivery/studio-version', ready: 'run-studio-version' },
  { area: 'delivery', view: 'runbooks', hash: '#/delivery/runbooks', ready: 'run-delivery-runbooks' },
  { area: 'operations', view: 'overview', hash: '#/operations', ready: 'run-operations-tiles' },
  { area: 'operations', view: 'monitoring', hash: '#/operations/monitoring', ready: 'run-operations-monitoring' },
  { area: 'operations', view: 'infrastructure', hash: '#/operations/infrastructure', ready: 'remote-hosts-panel' },
  { area: 'operations', view: 'security', hash: '#/operations/security', ready: 'run-security' },
  { area: 'operations', view: 'incidents', hash: '#/operations/incidents', ready: 'run-operations-incidents' },
  { area: 'operations', view: 'recovery', hash: '#/operations/recovery', ready: 'run-operations-backups' },
  { area: 'operations', view: 'recovery', hash: '#/operations/backups', ready: 'run-operations-backups' },
] as const;

const PROTOTYPE_VIEWS = ['development', 'delivery', 'operations'] as const;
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
  await page.getByTestId('studio-view-tab-recovery').click();
  await expect.poll(() => hash(page)).toBe('#/operations/recovery');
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

test('Running now reflects the board and opens a card', async ({ page }) => {
  await page.goto('/#/development');
  await expect(page.getByTestId('run-development-kpis')).toBeVisible({ timeout: 30_000 });
  await settle(page);
  const progress = Number(await page.getByTestId('run-kpi-progress-value').innerText());
  const autoReview = Number((await page.getByTestId('run-kpi-progress').innerText()).match(/(\d+) more in/)?.[1]);
  await expect(page.getByTestId('run-running-row')).toHaveCount(progress + autoReview);
  const ready = Number(await page.getByTestId('run-kpi-ready-value').innerText());
  await expect(page.getByTestId('run-ready-row')).toHaveCount(Math.min(ready, 8));
  const running = page.getByTestId('run-development-running');
  await expect(running.getByRole('columnheader')).toHaveText(['Card', 'Title', 'Lane', 'Model', 'CLI', 'Since']);
  const card = running.getByRole('link').first();
  const href = await card.getAttribute('href');
  expect(href).toMatch(/^#\/tasks\//);
  await card.focus();
  await page.keyboard.press('Enter');
  await expect.poll(() => hash(page)).toBe(href);
});

const SHA = (digit: string) => digit.repeat(40);
const MOCK_RECORDS = {
  total: 2, offset: 0, limit: 25, items: [
    { id: 'deploy-82', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T11:33:00Z', fromCommit: SHA('a'), toCommit: SHA('b'),
      version: '0.9.6', responsible: 'Release manager', outcome: 'succeeded', outageSeconds: 47, cardsShipped: ['DEMO-1', 'DEMO-2'], note: 'Mocked record for layout review',
      steps: [
        { name: 'Build', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T10:39:00Z', outcome: 'succeeded' },
        { name: 'Full verification', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T10:47:00Z', outcome: 'failed', note: 'Six guards failed in verification' },
        { name: 'Decision', startedAtUtc: '2026-12-13T10:47:00Z', endedAtUtc: '2026-12-13T10:49:30Z', outcome: 'succeeded', note: 'Switch approved after triage' },
        { name: 'Switch', startedAtUtc: '2026-12-13T10:51:43Z', endedAtUtc: '2026-12-13T10:52:30Z', outcome: 'succeeded' },
        { name: 'Review hosts', startedAtUtc: '2026-12-13T10:53:00Z', endedAtUtc: '2026-12-13T11:33:00Z', outcome: 'succeeded' },
        { name: 'coding_install:runner-01', startedAtUtc: '2026-12-13T10:52:30Z', endedAtUtc: '2026-12-13T10:53:00Z', outcome: 'succeeded' },
      ] },
    { id: 'deploy-1', startedAtUtc: '2026-12-10T20:00:00Z', endedAtUtc: '2026-12-10T20:55:00Z', fromCommit: null, toCommit: SHA('a'),
      version: '0.9.5', outcome: 'rolled-back', outageSeconds: 61, cardsShipped: [], note: null, steps: [] },
  ],
};
const MOCK_MATRIX = {
  projects: [{
    projectId: PROJECT, statuses: [], tenantStatuses: [],
    installation: {
      version: '0.9.6', commit: SHA('b'), sinceUtc: '2026-12-13T10:52:30Z',
      branch: 'develop', tip: SHA('c'), verification: { state: 'red', atUtc: '2026-12-13T18:17:00Z' },
      components: [
        { id: 'studio-api', name: 'Studio API', machine: 'runner-01', version: '0.9.6', commit: SHA('b'), health: 'Responding' },
        { id: 'gate:g1', name: 'gate-01 · gate', machine: 'gate-01', version: null, commit: null, health: 'Reporting',
          seenAtUtc: '2026-12-13T11:00:00Z' },
        { id: 'runner:r1', name: 'review-01 · review', machine: 'runner-02', version: '0.9.56', commit: null, health: 'Stale heartbeat',
          seenAtUtc: '2026-12-13T10:58:00Z' },
      ],
    },
  }, { projectId: 'PROJ-002', statuses: [], tenantStatuses: [] }],
};

async function mockDeployReads(page: Page): Promise<void> {
  await page.route('**/api/deploy/matrix', route => route.fulfill({ json: MOCK_MATRIX }));
  await page.route('**/api/operations/deploy-records**', route => route.fulfill({ json: MOCK_RECORDS }));
}

test('joins the running deploy to verification and shows observed installation environments', async ({ page }) => {
  await mockDeployReads(page);
  await page.goto('/#/development');
  const panel = page.getByTestId('run-development-after-deploy');
  await expect(panel.getByRole('heading')).toHaveText('Develop after Deploy 82');
  await expect(panel).toContainText('Six guards failed in verification');
  await expect(panel).toContainText('Switch approved after triage');
  await expect(page.getByTestId('run-kpi-production')).toContainText('Deploy 82');
  await panel.getByRole('link', { name: 'Deploy flow' }).click();
  await expect.poll(() => hash(page)).toBe('#/delivery/flow');
  await expect(page.getByTestId('run-deploy-step-duration')).toHaveText(['6 min', '14 min', '2.5 min', '47 s', '40 min', '30 s']);

  await page.getByTestId('studio-view-tab-environments').click();
  const rows = page.getByTestId('run-installation-environment');
  await expect(rows.locator('td:first-child')).toHaveText(['Production', 'Gate worker', 'Review hosts', 'develop']);
  await expect(rows.nth(1)).toContainText('Reporting');
  await expect(rows.nth(2)).toContainText('Stale heartbeat');
  await expect(page.getByTestId('run-kpi-deploys-value')).toHaveText('2');
  await expect(page.getByTestId('run-kpi-duration')).toContainText('20 min');
});

for (const theme of THEMES) {
  test(`shows deploy responsibility and missing-record warning in ${theme}`, async ({ page }) => {
    await mockDeployReads(page);
    await setTheme(page, theme);
    await page.goto('/#/delivery/history');
    await expect(page.getByRole('columnheader', { name: 'Responsible' })).toBeVisible();
    await expect(page.getByTestId('run-history-row').first()).toContainText('Release manager');
    await page.screenshot({ path: resolve(RESULTS, `deploy-history-${theme}.png`) });
    await page.setViewportSize({ width: 390, height: 844 });
    const history = page.getByTestId('run-delivery-history');
    await history.getByRole('columnheader', { name: 'Responsible' }).scrollIntoViewIfNeeded();
    await page.screenshot({ path: resolve(RESULTS, `deploy-history-phone-${theme}.png`) });
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.route('**/api/operations/deploy-records**', route =>
      route.fulfill({ json: { ...MOCK_RECORDS, missingRecordVersion: '0.9.7' } }));
    await page.goto('/#/operations');
    await expect(page.getByRole('alert').filter({ hasText: 'Deploy without record' })).toContainText('0.9.7');
    await page.screenshot({ path: resolve(RESULTS, `deploy-warning-${theme}.png`) });
    await page.setViewportSize({ width: 390, height: 844 });
    await page.screenshot({ path: resolve(RESULTS, `deploy-warning-phone-${theme}.png`) });
  });
}

test('counts the whole deploy reporting window across history pages', async ({ page }) => {
  const recent = MOCK_RECORDS.items[0];
  await page.route('**/api/operations/deploy-records**', route => {
    const offset = Number(new URL(route.request().url()).searchParams.get('offset'));
    const items = offset === 0
      ? Array.from({ length: 25 }, (_, index) => ({ ...recent, id: `recent-${index}` }))
      : [{ ...recent, id: 'recent-last', startedAtUtc: '2026-12-09T00:00:00Z' },
        { ...recent, id: 'earlier', startedAtUtc: '2026-12-08T23:59:59Z' }];
    return route.fulfill({ json: { items, offset, total: 27, limit: 25 } });
  });
  await page.goto('/#/delivery');
  await expect(page.getByTestId('run-kpi-deploys-value')).toHaveText('26');
});

test('Runbooks switches projects and Incidents displays an open health incident', async ({ page }) => {
  await mockDeployReads(page);
  await page.route('**/api/projects/PROJ-001/deploy/runbooks', route => route.fulfill({ status: 503 }));
  await page.route('**/api/projects/PROJ-002/deploy/runbooks', route => route.fulfill({
    json: [{ name: 'Restart worker', steps: ['restart', 'verify'], environments: ['production'] }],
  }));
  await page.route('**/api/environment/health', route => route.fulfill({
    json: { environments: [{ project: 'Demo App', name: 'Production', environmentId: 'production',
      currentIncident: { id: 'incident-1', checkId: 'api', startedAt: '2026-12-14T06:00:00Z', firstError: 'API timeout' },
      incidentCardKey: 'DEMO-13',
    }] },
  }));
  await page.goto('/#/delivery/runbooks');
  await expect(page.getByRole('alert').filter({ hasText: 'Project runbooks' })).toBeVisible();
  await page.getByRole('combobox', { name: 'Project' }).selectOption('PROJ-002');
  await expect(page.getByTestId('run-delivery-runbooks')).toContainText('Restart worker');
  await expect(page.getByRole('link', { name: 'Open project runbooks' })).toHaveAttribute('href', '#/projects/proj-002/deploy?view=runbooks');
  await nav(page, 'operations');
  const escalations = page.getByTestId('run-operations-escalations');
  await expect(escalations.getByTestId('status-indicator').first()).toHaveText(/Review infrastructure|Integration|Host environment/);
  await page.getByTestId('studio-view-tab-incidents').click();
  const incidents = page.getByTestId('run-operations-incidents');
  await expect(incidents).toContainText('API timeout');
  await expect(incidents.getByTestId('status-indicator')).toHaveText('Active');
  await expect(incidents.getByRole('link', { name: 'DEMO-13' })).toHaveAttribute('href', '#/tasks/DEMO-13');
  await nav(page, 'operations');
  await expect(page.getByTestId('run-tile-backups')).toContainText('Not active');
  await expect(page.getByTestId('run-missing')).toHaveCount(0);
  await page.getByTestId('run-tile-backups').click();
  await expect(page.getByTestId('run-operations-backups')).toBeVisible();
});

test('Monitoring lists Studio outages and the services that did not come back after an unclean stop', async ({ page }) => {
  await mockDeployReads(page);
  await page.route('**/api/system/host-recovery', route => route.fulfill({
    json: {
      outages: [{
        outage: { id: 'a1', watcherHost: 'kori', healthUrl: 'https://studio.example/healthz', startedAt: '2026-12-22T11:44:00Z',
          detectedAt: '2026-12-22T11:49:00Z', endedAt: '2026-12-22T12:15:00Z', failedChecks: 31, symptoms: ['no-connection'] },
        durationSeconds: 1860,
      }],
      previousRun: { verdict: 'SilentKill', previousStartedAt: '2026-12-20T08:00:00Z', unclean: true },
      hosts: [{ host: 'runner-01', reportedAt: '2026-12-22T12:18:00Z', bootedAt: '2026-12-22T12:15:00Z', checkedCount: 5,
        notRunning: [{ kind: 'unit', name: 'agent-studio-website.service', state: 'failed', running: false, detail: 'result exit-code' }] }],
    },
  }));
  await page.goto('/#/operations/monitoring');
  const panel = page.getByTestId('host-recovery');
  await expect(panel.getByTestId('host-recovery-outage')).toContainText('31 min');
  await expect(panel.getByTestId('host-recovery-unclean')).toContainText('Unclean stop');
  await expect(panel.getByTestId('host-recovery-stopped')).toContainText('agent-studio-website.service');
  // AGT-5350 visual review: the panel in both themes at desktop and phone width.
  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await page.setViewportSize({ width: 1440, height: 900 });
    await panel.scrollIntoViewIfNeeded();
    await panel.screenshot({ path: resolve(RESULTS, `host-recovery-${theme}.png`) });
    await page.setViewportSize({ width: 390, height: 844 });
    await panel.scrollIntoViewIfNeeded();
    await expect.poll(() => panel.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true);
    await panel.screenshot({ path: resolve(RESULTS, `host-recovery-phone-${theme}.png`) });
  }
});

test('both Security tabs render the posture and can refresh it', async ({ page }) => {
  const snapshot = securityPostureFixture();
  let requests = 0;
  await page.route('**/api/security/posture', route => {
    requests++;
    return route.fulfill({ json: snapshot });
  });
  for (const area of ['development', 'operations']) {
    await nav(page, area);
    await page.getByTestId('studio-view-tab-security').click();
    await expect.poll(() => hash(page)).toBe(`#/${area}/security`);
    await expect(page.getByTestId('operations-security-total')).toHaveText('6');
    const before = requests;
    await page.getByTestId('operations-security-refresh').click();
    await expect.poll(() => requests).toBeGreaterThan(before);
  }
});

for (const theme of THEMES) {
  test(`captures the three Run overviews beside Increment 3 in ${theme} at 1440 × 900`, async ({ page }) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await mockDeployReads(page);
    await setTheme(page, theme);

    const prototype = await page.context().newPage();
    await prototype.setViewportSize({ width: 1440, height: 900 });
    for (const view of PROTOTYPE_VIEWS) {
      await page.goto(`/#/${view}`);
      const ready = view === 'development' ? 'run-development-after-deploy'
        : view === 'delivery' ? 'run-delivery-environments' : 'run-operations-escalations';
      await expect(page.getByTestId(ready)).toBeVisible();
      await settle(page);
      await page.screenshot({ path: resolve(RESULTS, `studio-${view}-1440-${theme}--mocked.png`) });

      await prototype.goto(`${pathToFileURL(PROTOTYPE).href}#${view}`);
      await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
      await expect(prototype.getByRole('heading', { name: new RegExp(`^${view} ·`, 'i') })).toBeVisible();
      await prototype.screenshot({ path: resolve(RESULTS, `prototype-${view}-1440-${theme}.png`) });
    }
    await prototype.close();
    expect(errors).toEqual([]);
  });
}

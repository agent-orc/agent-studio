import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { openSidebarItem } from '../helpers/studio-nav';
import { installRoutes } from '../helpers/ui-foundation-surfaces';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { SNAPSHOT } from '../../src/mockups/usage-chips/app/usage-chips.fixtures';

test.use({ viewport: { width: 1440, height: 900 }, serviceWorkers: 'block', reducedMotion: 'reduce' });

async function fixture(page: Page) {
  await installRoutes(page);
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  await page.route('**/healthz', route => route.fulfill({
    json: 'ok', headers: { 'X-Agent-Studio-Tag': 'v2.14.0', 'X-Agent-Studio-Commit': 'abcd12345' },
  }));
  await page.route('**/api/v1/management/status', route => route.fulfill({
    json: {
      server: { id: 'studio', url: 'https://tasks.example.test', version: 'v2.14.0', uptimeSeconds: 86400 },
      health: { state: 'healthy', ready: true }, store: {}, evidence: {}, runners: [],
      maintenance: { mode: 'active' }, migrations: [], backups: { items: [] }, security: { available: true },
    },
  }));
  const time = new Date();
  const providers = [
    { cliType: 'codex', usedPct: 73, plan: 'Pro', completion: 'turn.completed' },
    { cliType: 'claude', usedPct: 23, plan: 'Max', completion: 'result' },
  ];
  await page.route('**/api/v1/management/host-releases', route => route.fulfill({
    json: {
      stable: { version: 'v2.14.0' },
      hosts: [
        { runnerId: 'runner-a', hostId: 'host-a', name: 'Coding runner', role: 'coding', release: { version: 'v2.14.0' }, heartbeatStale: false },
        { runnerId: 'runner-b', hostId: 'host-b', name: 'Review runner', role: 'review', release: { version: 'v2.13.1' }, heartbeatStale: true },
      ],
    },
  }));
  await page.route('**/api/v1/management/environment', route => route.fulfill({
    json: {
      controlHost: 'studio-control',
      gateWorkers: [{ id: 'gate-a', name: 'gate-a', slots: 3, busy: 1, lastHeartbeat: time.toISOString() }],
    },
  }));
  await page.route('**/api/v1/management/backups', route => route.fulfill({
    json: { state: 'ok', running: false, warnings: [], backups: [], offHost: { kind: 'S3' } },
  }));
  await page.route('**/api/cli/quota', route => route.fulfill({
    json: {
      at: time.toISOString(), ttlSeconds: 600, snapshots: providers.map(provider => ({
        cliType: provider.cliType, fetchedAt: time.toISOString(), plan: provider.plan, source: 'fixture', error: null,
        windows: [{
          label: 'Weekly', windowHours: 168, usedPct: provider.usedPct, used: null, limit: null, unit: '%',
          resetAt: new Date(time.getTime() + 2 * 86400_000).toISOString(),
        }],
      })),
    },
  }));
  const caps = { defaultCapPct: 95, caps: { codex: { Weekly: 85 }, claude: { Weekly: 90 } } };
  let failNextCapUpdate = true;
  await page.route('**/api/cli/quota/caps', async route => {
    if (route.request().method() === 'PUT') {
      const update = route.request().postDataJSON();
      expect(update).toEqual({ cliType: 'codex', windowLabel: 'Weekly', capPct: 86 });
      if (failNextCapUpdate) {
        failNextCapUpdate = false;
        await route.fulfill({ status: 400, json: { error: 'Cap rejected by fixture' } });
        return;
      }
      caps.caps.codex.Weekly = update.capPct;
    }
    await route.fulfill({ json: caps });
  });
  await page.route('**/api/cli/quota/claude-parallel-limit', route => route.fulfill({
    json: { limit: 6, activeAttempts: 4, defaultLimit: 6, minLimit: 1, maxLimit: 40, canChange: true },
  }));
  await page.route('**/api/cli/quota/wait-policy', route => route.fulfill({ json: { enabled: true, thresholdMinutes: 30 } }));
  await page.route('**/api/cli/quota/history*', route => route.fulfill({ json: { windows: [] } }));
  await page.route('**/api/cli/contracts', route => route.fulfill({
    json: providers.map(provider => ({
      cliType: provider.cliType, transport: 'NDJSON', sessionStartSignal: 'session.start',
      completionSignal: provider.completion, failureSignal: 'error', usageSource: 'usage', typed: true,
    })),
  }));
  await page.route('**/api/model-selection/policy', route => route.fulfill({
    json: { version: 1, consumers: {}, migration: { inheritedSteps: 0, explicitSteps: 0, projects: 0, applied: true } },
  }));
  await page.route('**/api/cli/model-routing/policy', route => route.fulfill({
    json: { economyMode: false, version: 'v1', tiers: [] },
  }));
  await page.route('**/api/watcher/status', route => route.fulfill({ json: { options: { enabled: false } } }));
  await page.route('**/api/model-selection/effective*', route => route.fulfill({ json: { routes: [] } }));
  await page.route('**/api/model-selection/events*', route => route.fulfill({ json: { events: [], nextCursor: null } }));
  await page.route('**/api/usage/cockpit*', route => route.fulfill({
    json: {
      ...SNAPSHOT,
      workspaceId: new URL(route.request().url()).searchParams.get('workspaceId') ?? 'ws',
      clis: [], runs: [], slots: [],
      cost: { ...SNAPSHOT.cost, weekUsd: 38.41, projects: [] },
    },
  }));
}

for (const theme of ['light', 'dark'] as const) {
  test(`Installation and Workspace settings in ${theme}`, async ({ page }, testInfo) => {
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    const output = process.env.JOB_RESULTS_DIR ?? testInfo.outputDir;
    mkdirSync(output, { recursive: true });
    const capture = async (view: string) => {
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
      await page.screenshot({ path: join(output, `${view}-${theme}.png`), animations: 'disabled' });
    };

    await fixture(page);
    await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
    await page.goto('/#/installation');
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
    await expect(page.getByRole('heading', { name: 'Installation', exact: true })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Services and hosts' })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Operator access' })).toBeVisible();
    await expect(page.getByRole('row', { name: /Review runner/ })).toContainText('Heartbeat stale');
    await expect(page.getByRole('row', { name: /Task Server/ })).toContainText('Healthy');
    await expect(page.getByRole('row', { name: /Gate worker/ })).toContainText('1/3 slots in use');
    await expect(page.getByRole('row', { name: /Backups/ })).toContainText('Backups current');
    await expect(page.getByTestId('installation-overview')).toContainText('6 open cards visible to you');
    await capture('installation');
    const refresh = page.waitForResponse('**/api/v1/management/host-releases');
    await page.getByRole('button', { name: 'Refresh status' }).click();
    expect((await refresh).ok()).toBe(true);
    await page.getByRole('button', { name: 'First-run checklist' }).click();
    await expect(page).toHaveURL(/#\/installation\/setup$/);
    await expect(page.getByTestId('first-run-checklist')).toBeVisible();
    await page.getByRole('button', { name: 'Installation overview' }).click();
    await expect(page).toHaveURL(/#\/installation$/);

    await openSidebarItem(page, 'settings');
    const tabs = page.getByRole('tablist', { name: 'Workspace settings' });
    await expect(tabs.getByRole('tab')).toHaveText([
      'Models and CLIs', 'Quota and Guardrails (G4)', 'Review and Automation',
      'Notifications', 'Security and T2', 'Appearance and Shortcuts',
    ]);
    await expect(tabs.getByRole('tab', { name: 'Models and CLIs' })).toHaveAttribute('aria-selected', 'true');
    const contracts = page.getByRole('table', { name: 'CLI completion contracts' });
    await expect(contracts.getByRole('row', { name: /Codex/ })).toContainText('turn.completed');
    await expect(contracts.getByTestId('cli-contract-typed-codex')).toHaveAttribute('data-tone', 'success');
    const subscriptionBar = page.getByRole('progressbar', { name: 'Codex Weekly used' });
    await expect(subscriptionBar).toHaveAttribute('aria-valuenow', '73');
    await capture('settings');
    await page.getByRole('button', { name: 'Metered (API equivalent)' }).click();
    await expect(page.getByText('$38.41')).toBeVisible();
    await capture('settings-metered');
    await page.getByRole('button', { name: 'Subscription', exact: true }).click();
    await expect(subscriptionBar).toBeVisible();

    await tabs.getByRole('tab', { name: 'Quota and Guardrails (G4)' }).click();
    await expect(page).toHaveURL(/#\/workspace\/settings\/guardrails$/);
    await expect(page.getByRole('heading', { name: 'Usage caps' })).toBeVisible();
    await expect(subscriptionBar).toHaveAttribute('aria-valuenow', '73');
    await expect(page.getByRole('heading', { name: 'Quota reset wait' })).toBeVisible();
    const slider = page.getByRole('slider', { name: 'Cap percent for Codex Weekly' });
    await expect(slider).toHaveValue('85');
    await capture('guardrails');
    await slider.press('ArrowRight');
    await expect(page.getByTestId('cli-admin-error')).toContainText('Cap rejected by fixture');
    await expect(slider).toHaveValue('85');
    const save = page.waitForResponse(response => response.url().endsWith('/api/cli/quota/caps')
      && response.request().method() === 'PUT');
    await slider.press('ArrowRight');
    expect((await save).ok()).toBe(true);
    await expect(slider).toHaveValue('86');
    await page.reload();
    await expect(tabs.getByRole('tab', { name: 'Quota and Guardrails (G4)' })).toHaveAttribute('aria-selected', 'true');
    await expect(slider).toHaveValue('86');

    await page.setViewportSize({ width: 1024, height: 900 });
    const notifications = tabs.getByRole('tab', { name: 'Notifications' });
    if (await notifications.isVisible()) {
      await notifications.click();
    } else {
      await tabs.getByTestId('pane-tabs-overflow').click();
      await page.getByTestId('pane-tabs-overflow-item-notifications').click();
    }
    await expect(page).toHaveURL(/#\/workspace\/settings\/notifications$/);
    await expect(page.getByRole('link', { name: 'Open Operator feed' })).toHaveAttribute('href', '#/feed');
    expect(pageErrors).toEqual([]);
  });
}

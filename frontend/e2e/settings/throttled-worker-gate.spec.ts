import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { openAreaView } from '../helpers/studio-nav';
import { setTheme } from '../helpers/theme';

const HOST = 'agent-runner-01';
const WORKER = 'agent-runner.service/worker-bdd641a8fd4549ec85a8d19dad049f42-4d9d951b';
const PLAIN = 'Claiming: load 0.6 per core below 1.5';
const THROTTLED = `${PLAIN}; one worker is at its memory limit`;
const SHOTS = join(process.env.JOB_RESULTS_DIR ?? join(process.cwd(), 'test-results'), 'visual-review');

async function stubHost(page: Page, gate: () => Record<string, unknown>): Promise<void> {
  const seenAt = new Date().toISOString();
  await page.route('**/api/clients', route => route.fulfill({ json: [{
    id: HOST, displayName: HOST, kind: 'service', registeredAt: seenAt, lastSeenAt: seenAt,
    runnerGitStatus: 'ready', runnerDaemonState: 'running', runnerActiveSlots: 7, runnerAvailableSlots: 2,
  }] }));
  await page.route('**/api/clients/*/telemetry?window=*', route => route.fulfill({ json: {
    clientId: HOST, window: '1h', findings: [], points: [{ timestamp: seenAt, cpuPercent: 61, load1: 7.2,
      cpuCores: 12, activeSlots: 7, memoryUsedBytes: 28_000_000_000, memoryTotalBytes: 67_000_000_000 }],
  } }));
  await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({ json: [{
    runnerId: HOST, name: HOST, hostId: HOST, instanceId: `${HOST}:coding`, runnerVersion: '0.9.6',
    protocolVersion: 3, status: 'active', registeredAt: seenAt, lastSeenAt: seenAt,
    hostAdmission: { hostId: HOST, admissionState: 'open' }, roleMaxParallelism: 9, effectiveMaxParallelism: 9,
    capabilities: [{ key: 'executor:coding', category: 'executor', advertisedStatus: 'ready', healthState: 'healthy',
      advertisedAt: seenAt, freshUntil: new Date(Date.now() + 600_000).toISOString(), isFresh: true,
      consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [] }],
    telemetry: { observedAt: seenAt, cpuPercent: 61, load1: 7.2, cpuCores: 12, activeSlots: 7,
      memoryUsedBytes: 28_000_000_000, memoryTotalBytes: 67_000_000_000, claimLoadGate: gate() },
  }] }));
}

async function expectInside(page: Page, gate: Locator): Promise<void> {
  await expect.poll(() => gate.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true);
  const box = (await gate.boundingBox())!;
  expect(box.x).toBeGreaterThanOrEqual(0);
  expect(box.x + box.width).toBeLessThanOrEqual(page.viewportSize()!.width);
}

/** AGT-5623: an open gate says that one worker causes the pressure and names it on demand. */
test('an open claim gate names the throttled worker on hover and focus', async ({ page }) => {
  test.setTimeout(180_000);
  mkdirSync(SHOTS, { recursive: true });
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  let gateFacts: Record<string, unknown> = {};
  await stubHost(page, () => ({ state: 'open', loadPerCore: 0.6, threshold: 1.5, sustainedSeconds: 0,
    since: null, activeSlots: 7, ...gateFacts }));

  for (const phase of ['before', 'after'] as const) {
    // Without a throttled worker the gate reads as it did before this card.
    gateFacts = phase === 'before' ? {}
      : { reason: 'worker-throttled', throttledWorker: WORKER, memoryPressureAvg10: 66 };
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto(`/#/workspace/settings/environment?host=${HOST}`);
      await page.reload();
      const gate = page.getByTestId('remote-host-detail-row').getByTestId('remote-host-claim-load-gate');
      await expect(gate).toHaveText(phase === 'before' ? PLAIN : THROTTLED);
      await gate.scrollIntoViewIfNeeded();
      await expectInside(page, gate);
      if (phase === 'after') await gate.focus();
      const tooltip = page.getByRole('tooltip');
      if (phase === 'after') await expect(tooltip).toContainText(`The memory pressure of 66.0% comes from ${WORKER}`);
      else await expect(gate).not.toHaveAttribute('tabindex');
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(SHOTS, `host-gate-${phase}-${width}-${theme}.png`), animations: 'disabled' });
      }
      if (phase === 'after') {
        await expectInside(page, tooltip);
        await page.keyboard.press('Escape');
        await expect(tooltip).toHaveCount(0);
      }
    }
  }

  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto('/');
  await openAreaView(page, 'operations', 'environment');
  const flowGate = page.getByTestId('environment-flow').locator(`[data-host-id="${HOST}"]`).getByTestId('status-indicator')
    .filter({ hasText: THROTTLED });
  for (const width of [1280, 390]) {
    await page.setViewportSize({ width, height: 900 });
    await flowGate.scrollIntoViewIfNeeded();
    await expectInside(page, flowGate);
    await flowGate.focus();
    await expect(page.getByRole('tooltip')).toContainText(WORKER);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(SHOTS, `environment-gate-${width}-${theme}.png`), animations: 'disabled' });
    }
    // Focus opens the tooltip, so the next width needs a new focus.
    await flowGate.blur();
  }
  expect(pageErrors).toEqual([]);
});

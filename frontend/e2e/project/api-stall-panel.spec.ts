import { test, expect, type Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api } from '../helpers/api';
import { setTheme } from '../helpers/theme';

/**
 * AGT-3369 evidence: Operations shows the Studio API's own stall detector.
 *   1. Against the real backend, the panel renders the live detector status.
 *   2. With the detector route stubbed to the 1 November 2026 finding (a
 *      61-second stall), the panel raises the alarm and lists the stalls with
 *      their delay, GC pause and thread-pool figures, in both themes.
 *
 *   3. AGT-4744: the panel shows the API's memory against its limit, and with
 *      the memory route stubbed above the 70 % warning it names the crossing
 *      and the largest owners, in both themes.
 *   4. AGT-4798: the live backend reports its four byte-budgeted caches, and
 *      the stubbed reading lists them with entries, size and budget.
 *
 * Screenshots land in JOB_RESULTS_DIR when set, otherwise in a sibling
 * playwright-screenshots/ tree.
 */

interface WatchPath { name: string; path: string }

const SCREENSHOT_DIR = (() => {
  const fromEnv = process.env.JOB_RESULTS_DIR;
  if (fromEnv && fromEnv.trim()) return path.join(fromEnv, 'api-stall-panel');
  return path.resolve(__dirname, '..', '..', 'playwright-screenshots', 'api-stall-panel');
})();

let projectName = '';

test.beforeAll(async () => {
  fs.mkdirSync(SCREENSHOT_DIR, { recursive: true });
  const paths = await api<WatchPath[]>('/api/watch-paths');
  expect(paths.length).toBeGreaterThan(0);
  projectName = paths[0].name;
});

function slugFor(name: string): string {
  return name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
}

async function openOperations(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto(`/#/projects/${slugFor(projectName)}/operations`);
  await expect(page.getByTestId('project-operations-area')).toBeVisible({ timeout: 15_000 });
}

test('Operations shows the live API stall detector', async ({ page }) => {
  await openOperations(page);

  const panel = page.getByTestId('api-stall-panel');
  await expect(panel).toBeVisible({ timeout: 15_000 });
  // A loaded test host may record a slow tick; the status is whatever the
  // detector reports, never missing.
  await expect(panel).toHaveAttribute('data-status', /^(ok|warning|alarm)$/);
  await expect(page.getByTestId('api-stall-status')).toHaveText(/Responsive|Slow|Stalled/);
  await expect(page.getByTestId('api-memory')).toHaveAttribute('data-status', /^(ok|warning|critical)$/);
  await expect(page.getByTestId('api-memory-summary')).toContainText('GiB');
  await expect(page.getByTestId('api-latency-routes')).toBeVisible();
  const caches = page.getByTestId('api-memory-caches').locator('tbody tr');
  await expect(caches).toHaveCount(4);
  for (const name of ['git-sha-range', 'git-head-keyed', 'board-bodies', 'search-task-text']) {
    await expect(page.getByTestId('api-memory-caches').locator(`tr[data-cache="${name}"]`)).toHaveCount(1);
  }

  await panel.screenshot({ path: path.join(SCREENSHOT_DIR, '01-live-detector.png') });
});

test('Operations raises the alarm for a stall above five seconds', async ({ page }) => {
  await page.route('**/api/diagnostics/api-stalls', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({
      status: 'alarm',
      checkedAtUtc: '2026-11-01T09:12:00Z',
      intervalMs: 500,
      warningThresholdMs: 1000,
      alarmThresholdMs: 5000,
      alarmWindowMinutes: 60,
      maxDelayMs: 61_000,
      recent: [
        { detectedAtUtc: '2026-11-01T09:10:00Z', delayMs: 61_000, gcPauseMs: 58_200, threadPoolThreads: 1480, pendingWorkItems: 312, processThreads: 1530 },
        { detectedAtUtc: '2026-11-01T09:04:30Z', delayMs: 7_400, gcPauseMs: 6_900, threadPoolThreads: 1210, pendingWorkItems: 95, processThreads: 1260 },
        { detectedAtUtc: '2026-11-01T08:58:10Z', delayMs: 1_300, gcPauseMs: 0, threadPoolThreads: 64, pendingWorkItems: 12, processThreads: 120 },
      ],
    }),
  }));
  await openOperations(page);

  const panel = page.getByTestId('api-stall-panel');
  await expect(panel).toHaveAttribute('data-status', 'alarm');
  await expect(page.getByTestId('api-stall-status')).toHaveText('Stalled');
  await expect(page.getByTestId('api-stall-summary')).toContainText('61.0 s');
  const rows = page.getByTestId('api-stall-recent').locator('tbody tr');
  await expect(rows).toHaveCount(3);
  await expect(rows.nth(0)).toHaveAttribute('data-alarm', 'true');
  await expect(rows.nth(0)).toContainText('58.2 s');
  await expect(rows.nth(0)).toContainText('1480');
  await expect(rows.nth(2)).toHaveAttribute('data-alarm', 'false');

  for (const theme of ['dark', 'light'] as const) {
    await setTheme(page, theme);
    await panel.screenshot({ path: path.join(SCREENSHOT_DIR, `02-alarm-${theme}.png`) });
  }
});

test('Operations warns when the API passes 70 percent of its memory limit', async ({ page }) => {
  const gib = 1024 ** 3;
  await page.route('**/api/diagnostics/api-memory', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({
      status: 'warning',
      checkedAtUtc: '2026-12-06T21:52:40Z',
      startedAtUtc: '2026-12-06T17:17:53Z',
      intervalSeconds: 15,
      warningPercent: 70,
      criticalPercent: 85,
      usedBytes: 14.5 * gib,
      limitBytes: 20 * gib,
      limitSource: 'cgroup',
      percent: 72.5,
      gcHeapBytes: 13.1 * gib,
      gcCommittedBytes: 14.2 * gib,
      containerUsedBytes: 15.8 * gib,
      peakBytes: 14.5 * gib,
      peakAtUtc: '2026-12-06T21:52:40Z',
      startupPeakBytes: 2.1 * gib,
      startupWindowMinutes: 10,
      lastCrossing: {
        detectedAtUtc: '2026-12-06T21:52:10Z',
        level: 'warning',
        usedBytes: 14.1 * gib,
        limitBytes: 20 * gib,
        percent: 70.5,
        gcHeapBytes: 12.8 * gib,
        topConsumers: [
          { owner: 'TaskIndexCache', field: '_folderFacts', items: 4017, estimatedBytes: 310 * 1024 ** 2 },
          { owner: 'GitService', field: '_shaRangeCache', items: 512, estimatedBytes: 64 * 1024 ** 2 },
          { owner: 'BoardReadConcurrencyGate', field: '_bodies', items: 12, estimatedBytes: 51 * 1024 ** 2 },
        ],
      },
      caches: {
        estimatedBytes: 171.5 * 1024 ** 2,
        budgetBytes: 320 * 1024 ** 2,
        items: [
          { name: 'git-sha-range', owner: 'GitService', entries: 140, estimatedBytes: 61.2 * 1024 ** 2, budgetBytes: 64 * 1024 ** 2, estimateMethod: 'walked value graph' },
          { name: 'git-head-keyed', owner: 'GitService', entries: 48, estimatedBytes: 9.8 * 1024 ** 2, budgetBytes: 64 * 1024 ** 2, estimateMethod: 'walked value graph' },
          { name: 'board-bodies', owner: 'BoardReadConcurrencyGate', entries: 7, estimatedBytes: 59.5 * 1024 ** 2, budgetBytes: 64 * 1024 ** 2, estimateMethod: 'body byte length' },
          { name: 'search-task-text', owner: 'GlobalSearchIndexes', entries: 3778, estimatedBytes: 41 * 1024 ** 2, budgetBytes: 128 * 1024 ** 2, estimateMethod: '2 bytes per char' },
        ],
      },
    }),
  }));
  await openOperations(page);

  const memory = page.getByTestId('api-memory');
  await expect(memory).toHaveAttribute('data-status', 'warning');
  await expect(page.getByTestId('api-memory-status')).toHaveText('Memory high');
  await expect(page.getByTestId('api-memory-summary')).toContainText('14.5 of 20.0 GiB');
  const crossing = page.getByTestId('api-memory-crossing');
  await expect(crossing).toContainText('70.5');
  await expect(crossing).toContainText('TaskIndexCache._folderFacts about 310 MiB');
  await expect(page.getByTestId('api-memory-caches-summary')).toContainText('171.5');
  await expect(page.getByTestId('api-memory-caches').locator('tr[data-cache="board-bodies"]')).toContainText('59.5');

  const panel = page.getByTestId('api-stall-panel');
  for (const theme of ['dark', 'light'] as const) {
    await setTheme(page, theme);
    await panel.screenshot({ path: path.join(SCREENSHOT_DIR, `03-memory-warning-${theme}.png`) });
  }
});

test('Operations shows request latency and per-route warning states', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') pageErrors.push(message.text());
  });
  // The fixture has no Quality Studio binding. Keep the same unavailable
  // state the app shows for a missing binding without an unrelated console error.
  await page.route('**/api/integrations/quality-studio/status**', route => route.fulfill({ json: {
    state: 'unreachable', configured: false, owner: false, repositoryId: null,
  } }));
  const checkedAtUtc = '2026-12-10T20:30:00Z';
  await page.route('**/api/diagnostics/api-latency', route => route.fulfill({
    json: {
      asOfUtc: checkedAtUtc,
      checkedAtUtc,
      lastHour: [
        { method: 'GET', route: '/api/usage/cockpit', p50Ms: 100, p95Ms: 500, maxMs: 568, count: 1000 },
        { method: 'GET', route: '/api/tasks/grouped', p50Ms: 500, p95Ms: 1000, maxMs: 1779, count: 75 },
        { method: 'POST', route: '/api/tasks/{jobId}/move', p50Ms: 5000, p95Ms: 10_000, maxMs: 15_368, count: 19 },
        { method: 'GET', route: '/api/tasks/{jobId}', p50Ms: 250, p95Ms: 500, maxMs: 1793, count: 39 },
        { method: 'GET', route: '/api/tasks/archive', p50Ms: 250, p95Ms: 950, maxMs: 950, count: 13 },
        { method: 'GET', route: '/api/projects/{projectName}/test-runs', p50Ms: 17_800, p95Ms: 17_800, maxMs: 17_800, count: 1 },
      ],
      last24Hours: [],
      warnings: [
        { method: 'GET', route: '/api/tasks/grouped', thresholdMs: 2000, minimumCount: 10, status: 'ok', raisedAtUtc: null },
        { method: 'POST', route: '/api/tasks/{jobId}/move', thresholdMs: 5000, minimumCount: 3, status: 'warning', raisedAtUtc: checkedAtUtc },
      ],
    },
  }));
  await openOperations(page);

  const latency = page.getByTestId('api-latency');
  const rows = latency.getByTestId('api-latency-routes').locator('tbody tr');
  await expect(rows).toHaveCount(5);
  await expect(rows.first().locator('code')).toHaveText('GET /api/projects/{projectName}/test-runs');
  await expect(rows.nth(1).locator('td')).toHaveText(['POST /api/tasks/{jobId}/move', '10,000', '15,368', '19']);
  const warnings = latency.getByTestId('api-latency-warning');
  await expect(warnings).toHaveCount(2);
  await expect(warnings.nth(0)).toHaveAttribute('data-status', 'ok');
  await expect(warnings.nth(1)).toHaveAttribute('data-status', 'warning');
  await expect(warnings.nth(1)).toContainText('Card moves slow');

  const round = process.env.PW_API_LATENCY_SCREENSHOT_ROUND ?? 'final';
  for (const [device, width, height] of [['desktop', 1440, 900], ['phone', 390, 844]] as const) {
    await page.setViewportSize({ width, height });
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await expect.poll(() => latency.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await latency.screenshot({ path: path.join(SCREENSHOT_DIR, `latency-${round}-${device}-${theme}.png`) });
    }
  }
  expect(pageErrors).toEqual([]);
});

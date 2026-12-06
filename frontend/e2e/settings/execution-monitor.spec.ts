import { test, expect, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { TaskState } from '../../src/app/models/task.model';
import { sampleColours, setTheme } from '../helpers/theme';
import { contrastRatio } from '../helpers/contrast';
import { api } from '../helpers/api';
import { createJob } from '../helpers/jobs';

test.use({ serviceWorkers: 'block', timezoneId: 'UTC' });

const minute = 60_000;
const variants = [
  { width: 1440, height: 900, name: 'desktop' },
  { width: 390, height: 844, name: 'phone' },
];
const directory = process.env.JOB_RESULTS_DIR ?? 'test-results';
const captureRound = process.env.EXECUTION_CAPTURE_ROUND ?? 'final';

async function mockEvidence(page: Page, drillCard = 'AGT-4430') {
  const now = Date.now();
  const at = (delta: number) => new Date(now + delta * minute).toISOString();
  const stamp = { observedAt: at(-0.2), freshUntil: at(1), observedBy: 'agent-runner-01' };
  const stale = { ...stamp, observedAt: at(-3), freshUntil: at(-1) };
  const runHost = { machineId: 'agent-runner-01', hostId: 'agent-runner-01', kind: 'physical' };
  const reviewHost = { machineId: 'kori-docker', hostId: 'kori-docker', kind: 'vm' };
  await page.route('**/api/v1/operations/structure/execution', route => route.fulfill({ json: {
    sampledAt: stamp.observedAt, asOf: at(0), stepSeconds: 15, windowSeconds: 900,
    frames: [{
      at: stale.observedAt, capacityAvailable: true, capacityTruncated: false,
      hostCpu: [{ location: reviewHost, wholeHostPercent: 3, logicalCores: 24, sample: stale }],
      containerCpu: [], roleSlots: [],
    }, {
      at: stamp.observedAt, capacityAvailable: true, capacityTruncated: false,
      hostCpu: [{ location: runHost, wholeHostPercent: 100, logicalCores: 12, sample: stamp }],
      containerCpu: [{
        location: runHost, containerId: 'task-server', role: 'Task Server', cpuCoresUsed: 3.66, sample: stamp,
      }],
      roleSlots: [{
        location: runHost, name: 'Coding executor', role: 'coding', executorId: 'run-01', instanceId: 'run-current',
        advertised: { slots: 14, sample: stamp }, occupied: { slots: 14, sample: stamp },
      }, ...['kori-review', 'kori-review-3'].map(executorId => ({
        location: reviewHost, name: executorId, role: 'review', executorId, instanceId: executorId + '-current',
        advertised: { slots: 3, sample: stamp }, occupied: { slots: 0, sample: stamp },
      }))],
    }],
    currentWorkloads: { sample: stamp, incomplete: false, bindings: [{
      sample: stamp, location: runHost, lease: {
        kind: 'coding', attemptId: 'run_4325', projectId: 'studio', cardId: 'fixture',
        cardKey: 'fixture::card-4325', cardReference: 'AGT-4325', executorId: 'run-01',
        instanceId: 'run-current', acquiredAt: at(-11), expiresAt: at(1),
      },
    }] },
  } }));

  const capabilityKey = 'model-acceptance:claude:claude-sonnet-5-5';
  const refused = [
    { cardReference: drillCard, stepId: 'aspect-visual-review', minutes: 79 },
    { cardReference: 'AGT-4316', stepId: 'post-ui-visual-verdict', minutes: 57 },
  ].map(({ cardReference, stepId, minutes }) => ({
    taskKey: 'fixture::' + cardReference, cardReference, project: 'Agent Studio', lane: TaskState.AutoReview,
    laneEntryAt: at(-minutes - 5), attemptId: 'review_' + cardReference, attemptCreatedAt: at(-minutes),
    lastDeliveredClaim: null, cause: 'unclaimable-plan-requirements', unfulfilledDependencyCount: null,
    refusals: [{
      executorId: 'kori-review-3', instanceId: 'current', hostId: 'kori-docker',
      observedAt: at(-1), reason: 'unclaimable-plan-requirements', capabilityKeys: [capabilityKey],
      steps: [{ stepId, capabilityKey }],
    }],
    coverage: [{ capabilityKey, status: 'all-eligible-hosts-refused', refusingHosts: 1 }],
  }));
  await page.route('**/api/watcher/queue-evidence?*', route => {
    expect(new URL(route.request().url()).searchParams.get('includeRounds')).toBe('true');
    return route.fulfill({ json: {
      observedAt: at(0), boardAvailable: true, waitingWorkTruncated: false, stallEpisodesTruncated: false,
      waitingWork: [{
        taskKey: 'fixture::AGT-4252', cardReference: 'AGT-4252', project: 'Agent Studio', lane: TaskState.Ready,
        laneEntryAt: at(-38), attemptId: null, cause: 'dependency', unfulfilledDependencyCount: 2,
        lastDeliveredClaim: null, refusals: [], coverage: [],
      }, ...refused],
      stallEpisodes: [{
        id: 'gap-1', taskKey: 'fixture::AGT-4430', cardReference: 'AGT-4430', project: 'Agent Studio',
        attemptId: 'review_AGT-4430', startedAt: at(-100), observedAt: at(-3), endedAt: at(-3),
        cause: null, state: 'resolved', activeJobs: 0, repairs: [{
          id: 'repair-1', action: 'review_claim_pause_scoped', at: at(-5), summary: 'Scoped the checkout claim pause.',
          executors: ['kori-review-3'], outcome: 'claim-observed', nextDeliveredClaim: {
            taskKey: 'fixture::AGT-4325', cardReference: 'AGT-4325', attemptId: 'review_AGT-4325',
            deliveredAt: at(-3), executorId: 'kori-review-3',
          },
        }],
      }],
      reviewRounds: [{
        taskKey: 'fixture::AGT-4252', cardReference: 'AGT-4252', project: 'Agent Studio', observedAt: at(0),
        deliveredCount: 1, rounds: [{ attemptId: 'review_AGT-4252', blockingAspects: ['code-quality'] }],
      }],
    } });
  });

  await page.route('**/api/cli/quota/history?*', route => {
    const cliType = new URL(route.request().url()).searchParams.get('cli');
    const forecast = {
      currentPct: 46, currentAt: at(-1), ratePctPerHour: 1.4, rateFrom: at(-172),
      forecastFullAt: at(2314), resetAt: at(8640), reachesFullBeforeReset: true, status: 'full-before-reset',
    };
    return route.fulfill({ json: {
      cliType, from: at(-180), to: at(0), hours: 3, rateLookbackHours: 3, retentionDays: 14, windows: cliType === 'gemini' ? [] : [{
        label: 'Weekly', kind: 'weekly', points: [],
        forecast: cliType === 'claude' ? {
          ...forecast, forecastFullAt: null, ratePctPerHour: 0, status: 'idle', reachesFullBeforeReset: false,
        } : forecast,
      }, ...(cliType === 'claude' ? [{
        label: 'Weekly (Sonnet)', kind: 'weekly', points: [],
        forecast: { ...forecast, currentAt: at(-30) },
      }] : [])],
    } });
  });
}

for (const viewport of variants) {
  for (const theme of ['light', 'dark'] as const) {
    test(`execution evidence at ${viewport.name} width in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width: viewport.width, height: viewport.height });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: 'reduce' });
      await mockEvidence(page);
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      await page.goto('/#/workspace/settings/operations');
      await setTheme(page, theme);
      const monitor = page.getByTestId('execution-monitor');
      await expect(monitor.getByText('97 min', { exact: true })).toBeVisible();
      await expect(monitor.getByText('Active jobs at stall observation').locator('..')).toHaveText(/^0\s*Active jobs at stall observation$/);
      await expect(monitor.getByText('Scoped the checkout claim pause.')).toBeVisible();
      await expect(monitor.getByText(/Claim observed/)).toContainText('kori-review-3');
      mkdirSync(directory, { recursive: true });
      const snap = (section: string) => page.screenshot({
        path: join(directory, `execution-${captureRound}-${viewport.name}-${theme}-${section}.png`),
        animations: 'disabled',
      });
      await snap('overview');
      const { color, bg } = await sampleColours(page, '[data-testid="execution-monitor"] nav button');
      expect(contrastRatio(color, bg)).toBeGreaterThanOrEqual(4.5);
      await monitor.getByRole('button', { name: 'Claims', exact: true }).click();
      await snap('claims');

      await monitor.getByRole('button', { name: 'Hosts', exact: true }).click();
      await expect(monitor.getByRole('link', { name: 'Open Execution Hosts' })).toHaveAttribute('href', /settings\/environment/);
      await expect(monitor.getByText('100%', { exact: true })).toBeVisible();
      await expect(monitor.getByText(/Task Server CPU/)).toContainText('3.66 cores');
      await expect(monitor.getByRole('link', { name: 'AGT-4325 · coding run' })).toHaveAttribute('href', /focus=step%3Acore-agent-run/);
      await snap('hosts');

      await monitor.getByRole('button', { name: 'Queue detail' }).click();
      await expect(monitor.getByRole('heading', { name: 'Queues', exact: true })).toBeFocused();
      const dependency = monitor.getByTestId('execution-wait').filter({ hasText: 'AGT-4252' });
      await expect(dependency).toContainText('38 min');
      await expect(dependency).toContainText('Waiting for dependencies to integrate · 2 outstanding');
      await snap('queues');

      const refusals = monitor.getByTestId('execution-refusal');
      await expect(refusals).toHaveCount(2);
      for (const [index, [card, step]] of [
        ['AGT-4430', 'aspect-visual-review'], ['AGT-4316', 'post-ui-visual-verdict'],
      ].entries()) {
        const refusal = refusals.nth(index);
        await expect(refusal).toContainText('All eligible hosts refused');
        await refusal.getByText('Inspect required capability', { exact: false }).click();
        await expect(refusal.getByRole('link', { name: step, exact: true }))
          .toHaveAttribute('href', new RegExp(`/tasks/${card}\\?focus=step%3A${step}`));
      }
      if (viewport.name === 'phone') {
        await refusals.first().scrollIntoViewIfNeeded();
        await snap('refusal-1');
        await refusals.last().scrollIntoViewIfNeeded();
        await snap('refusal-2');
      } else {
        await monitor.getByRole('heading', { name: 'Unclaimable attempts' }).scrollIntoViewIfNeeded();
        await snap('refusals');
      }

      await monitor.getByText('AGT-4252 · 1 delivered').click();
      await expect(monitor.getByText('code-quality', { exact: false })).toBeVisible();
      await expect(monitor.getByText('Flat series', { exact: false })).toBeVisible();
      await expect(monitor.getByText('Stale · 46% used')).toBeVisible();
      await expect(monitor.getByText(/No weekly samples/)).toBeVisible();
      await expect(monitor.getByText('1.40 percentage points / h').first()).toBeVisible();
      const quota = monitor.getByRole('link', { name: 'Open Quota forecast' });
      await monitor.locator('[data-quota-cli="codex"]').scrollIntoViewIfNeeded();
      await snap('quota');
      const overflow = await monitor.evaluate(element => ({
        monitor: element.scrollWidth > element.clientWidth + 1,
        document: document.documentElement.scrollWidth > window.innerWidth + 1,
      }));
      expect(overflow).toEqual({ monitor: false, document: false });
      expect(errors).toEqual([]);

      await quota.click();
      await expect(page.getByTestId('cli-admin-quota-forecast')).toBeFocused();
    });
  }
}

test('a refusal opens its exact pipeline step and its card run link opens the requested attempt', async ({ page }) => {
  const [project] = await api<{ path: string }[]>('/api/watch-paths');
  const { id } = await createJob({ watchPath: project.path, title: 'Execution monitor link proof', targetState: TaskState.Ready });
  try {
    const { info } = await api<{ info: { key: string } }>(
      `/api/tasks/${encodeURIComponent(id)}?watchPath=${encodeURIComponent(project.path)}`,
    );
    await mockEvidence(page, info.key);
    await page.route(`**/api/tasks/${encodeURIComponent(id)}/pipeline?*`, route => route.fulfill({ json: {
      pipeline: { id: 'monitor-test', displayName: 'Monitor test', version: 1, pre: [], core: [], post: [],
        allSteps: [{
          id: 'aspect-visual-review', displayName: 'Visual review', kind: 'aspect', runMode: 'parallel',
          dependsOn: [], idempotent: true, stub: false,
        }],
      },
      execution: null,
      cost: { steps: [] },
      config: {},
    } }));
    const openMonitor = () => page.goto('/#/workspace/settings/operations');
    await openMonitor();
    const refusal = page.getByTestId('execution-refusal').first();
    await refusal.getByText('Inspect required capability', { exact: false }).click();
    await refusal.getByRole('link', { name: 'aspect-visual-review' }).click();
    await expect(page.locator('[data-step-id="aspect-visual-review"]')).toBeFocused({ timeout: 20_000 });
    await openMonitor();
    await refusal.getByRole('link', { name: `${info.key} · Card run` }).click();
    await expect(page.getByRole('dialog', { name: `Review attempt review_${info.key}` })).toBeVisible({ timeout: 20_000 });
  } finally {
    await api(`/api/tasks/${encodeURIComponent(id)}?watchPath=${encodeURIComponent(project.path)}`, { method: 'DELETE' });
  }
});

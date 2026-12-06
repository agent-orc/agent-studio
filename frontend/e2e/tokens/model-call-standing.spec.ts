import { expect, test, type Locator } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';
import { modelCallScopeHash, modelCallScopeFromHash } from '../../src/app/features/tokens/model-call-navigation';

const from = '2026-11-27T21:52';
const until = '2026-11-28T09:12:07.230';
const start = Date.parse(from + 'Z');
const card = 'AGT-4249';
const snapshot = '72.0';
const host = 'agent-runner-01';

function totals(calls: number, tokens: number, listUsd: number, waits = 0) {
  return { calls, tokens, listUsd, waits, statusChecks: 0, freshInput: tokens, cachedInput: 0,
    unclassifiedInput: 0, output: 0, missingUsage: 0, pricedCalls: calls, unpricedTokens: 0 };
}

const sample = { card, run: 2, response: 'mc_' + 'a'.repeat(64), kind: 'wait' };
const coding = { host, step: 'coding', firstMs: start + 310_000, lastMs: start + 710_000,
  totals: totals(311, 48_690_000, 24.341, 173), example: sample,
  waiting: [{ classifier: 'AGT-4375 research classifier', responses: 173, knownTokens: 27_910_000, example: sample }] };
const creation = { host: 'task-server', step: 'auto-tag', firstMs: start + 12_000, lastMs: start + 12_000,
  totals: totals(1, 2000, 0.125), example: { ...sample, run: 1 } };
const review = { host: 'review-host', step: 'aspect-code-quality', firstMs: start + 750_000, lastMs: start + 830_000,
  totals: totals(3, 380_000, 0.25), example: { ...sample, run: 3 } };
const remediation = { ...coding, host: 'agent-runner-02', firstMs: start + 900_000, lastMs: start + 950_000,
  totals: totals(2, 15_000, 0.4), example: { ...sample, run: 4 }, waiting: [],
  provenance: { trigger: { cause: 'BlockingFinding', findingIds: ['finding-a', 'finding-b'], sharedFindingCost: true, round: 1 } } };
const integration = { host: 'gate-host', step: 'integration', firstMs: start + 980_000, lastMs: start + 1_000_000,
  totals: totals(1, 500, 0.125), example: { ...sample, run: 5 } };
const controls = [
  { host: 'task-server', step: 'auto-tag', firstMs: creation.firstMs, lastMs: creation.lastMs,
    executions: 1, source: 'Invocation ledger' },
  { host: 'review-host', step: 'aspect-code-quality', firstMs: review.firstMs, lastMs: review.lastMs,
    executions: 1, source: 'Review settlement' },
  { host: 'review-host', step: 'build-tests', firstMs: start + 720_000, lastMs: start + 749_000,
    processMs: 29_000, processIntervals: 1, source: 'Review settlement' },
];
const baseline = totals(318, 49_087_500, 25.241, 173);

test('Host pipeline and card lifecycle preserve evidence units, pinned scope and shared detail', async ({ page }) => {
  test.setTimeout(120_000);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error' && !message.text().includes('Failed to load resource')) errors.push(message.text());
  });
  await page.route('**/api/v1/projects', route => route.fulfill({ json: [
    { id: 'standing-evidence', displayName: 'Standing evidence', shortCode: 'AGT', sourceType: 'server' },
  ] }));
  await page.route('**/api/v1/projects/standing-evidence/model-calls/*', async route => {
    const url = new URL(route.request().url());
    const endpoint = url.pathname.split('/').at(-1);
    expect(url.searchParams.get('snapshot') ?? snapshot).toBe(snapshot);
    if (endpoint === 'pipeline' || endpoint === 'lifecycle') {
      expect(url.searchParams.get('fromMs')).toBe(String(start));
      expect(url.searchParams.get('untilMs')).toBe(String(Date.parse(until + 'Z')));
      const rows = endpoint === 'pipeline' ? [creation, coding, review, remediation, integration, ...controls]
        : [{ host: 'unknown', step: 'card-created', firstMs: start, lastMs: start, source: 'Task register' },
          creation, coding, review, remediation, integration, ...controls];
      await route.fulfill({ json: { snapshot, detailFromMs: 0, totals: baseline, providerPoints: [], rows, other: null } });
    } else if (endpoint === 'explore') {
      expect(url.searchParams.get('host')).toBe(host);
      expect(url.searchParams.get('step')).toBe('coding');
      const run = url.searchParams.get('run');
      await route.fulfill({ json: {
        totals: coding.totals,
        explorer: { snapshot, detailFromMs: 0, atomMs: 3_600_000, series: [], providerPoints: [], callsWithPoints: 0 },
        groups: run ? [] : [{ key: url.searchParams.has('group') ? card : '2', totals: coding.totals }],
        responses: run ? [{ id: sample.response, ordinal: 1, kind: 'wait', tokens: 100, listUsd: 0.02 }] : [],
        other: null, nextCursor: null,
      } });
    } else {
      expect(endpoint).toBe(sample.response);
      await route.fulfill({ json: { id: sample.response, ordinal: 1, happenedAtMs: coding.firstMs,
        timestampBasis: 'response-time', usageBasis: 'codex-export-response', linkBasis: 'verified-run',
        kind: 'wait', classifier: 'research', promptTokens: 90, freshInput: 90, cachedInput: 0, output: 10,
        listUsd: 0.02, serviceTier: 'standard', usageRevision: 1, model: 'gpt-6.2-sol' } });
    }
  });

  const results = process.env.JOB_RESULTS_DIR ?? 'test-results';
  mkdirSync(results, { recursive: true });
  const url = modelCallScopeHash('', new URLSearchParams({ project: 'standing-evidence', from, until, view: 'pipeline' }));
  for (const [device, viewport] of [
    ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await page.goto('/' + url);
      await setTheme(page, theme);
      const pipeline = page.getByRole('region', { name: 'Host pipeline', exact: true });
      const hotspot = pipeline.getByLabel('Measured waiting hotspot');
      await expect(hotspot).toContainText('173 of 311 observed responses');
      await expect(pipeline.getByText('29 s process time')).toBeVisible();
      await expect(pipeline.getByRole('link', { name: 'Explore auto tag' })).toBeVisible();
      expect(await pipeline.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await capture(pipeline, join(results, `host-pipeline-${device}-${theme}.png`));
      await hotspot.getByRole('link', { name: `Open ${card} lifecycle` }).click();
      const lifecycle = page.getByRole('region', { name: 'Card lifecycle', exact: true });
      await expect(lifecycle.getByText('Card created')).toBeVisible();
      await expect(lifecycle.getByText('Remediation charge · Shared findings')).toBeVisible();
      await expect(lifecycle.getByText('$25.241').last()).toBeVisible();
      expect(modelCallScopeFromHash(new URL(page.url()).hash).get('snapshot')).toBe(snapshot);
      expect(await lifecycle.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await capture(lifecycle, join(results, `card-lifecycle-${device}-${theme}.png`));
      if (device === 'desktop' && theme === 'light') {
        await lifecycle.getByLabel('Measured waiting hotspot').getByRole('link', { name: 'Open example response' }).click();
        const receipt = page.getByRole('region', { name: 'Response detail' });
        await expect(receipt).toContainText('Response 1');
        await expect(receipt).toContainText('research');
        await capture(receipt, join(results, 'lifecycle-shared-receipt.png'));
      }
    }
  }
  expect(errors).toEqual([]);
});

async function capture(region: Locator, path: string): Promise<void> {
  // Reveal the full standing view within the shell's scrolling pane for visual review.
  const markers = await region.evaluateHandle(element => {
    const ancestors: HTMLElement[] = [];
    for (let parent = element.parentElement; parent; parent = parent.parentElement) {
      if (parent.clientHeight < parent.scrollHeight || /auto|scroll|hidden|clip/.test(getComputedStyle(parent).overflowY)) {
        parent.setAttribute('data-standing-capture', '');
        ancestors.push(parent);
      }
    }
    return ancestors;
  });
  try {
    await region.screenshot({ path, style: `
      [data-standing-capture] {
        overflow-y: visible !important; height: auto !important; max-height: none !important;
        grid-template-rows: auto !important;
      }
    ` });
  } finally {
    await markers.evaluate(items => items.forEach(element => element.removeAttribute('data-standing-capture')));
    await markers.dispose();
  }
}

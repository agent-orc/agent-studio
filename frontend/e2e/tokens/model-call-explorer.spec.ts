import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

const source = process.env.MODEL_CALL_TEST_URL;
const credential = process.env.MODEL_CALL_TEST_READ_TOKEN;
const restrictedSession = process.env.MODEL_CALL_TEST_RESTRICTED_SESSION;
const project = 'coding-night';
const otherProject = 'separate-project';
const from = '2026-11-27T21:52';
const until = '2026-11-28T09:12:07.23';
const windowQuery = `fromMs=${Date.parse(from + 'Z')}&untilMs=${Date.parse(until + 'Z')}`;

test('Model Calls drills from the measured night to a response in an isolated Task Server', async ({ page, request }) => {
  test.skip(!source || !credential || !restrictedSession, 'Requires a standalone Task Server seeded with the validated coding night.');
  test.setTimeout(210_000);
  page.setDefaultTimeout(40_000);
  const headers = {
    Authorization: `Bearer ${credential}`,
    'X-Task-Protocol-Version': '2',
    'X-Task-Client-Version': '1.0.0',
  };
  const callsPath = (scope: string) => `/api/v1/projects/${scope}/model-calls`;
  const get = (path: string) => request.get(source + path, { headers });
  await page.route('**/api/v1/projects/*/model-calls/*', async route => {
    const url = new URL(route.request().url());
    const upstream = await get(url.pathname + url.search);
    await route.fulfill({ response: upstream });
  });
  await page.route('**/api/v1/projects', async route => {
    const response = await get('/api/v1/projects');
    const projects: { projectId: string; name: string; workspaceId: string; taskKeyPrefix: string }[] = await response.json();
    // The existing shell consumes the Studio registry shape. The ledger rows
    // and access decisions come from the standalone server without adaptation.
    await route.fulfill({ json: projects.map(item => ({
      id: item.projectId, displayName: item.name, workspaceId: item.workspaceId,
      shortCode: item.taskKeyPrefix, archived: false, sourceType: 'server',
    })) });
  });

  const unexpectedErrors: string[] = [];
  page.on('pageerror', error => unexpectedErrors.push(error.message));
  await page.goto('/#/workspace/settings/tokens');
  const entry = page.getByTestId('token-usage-nav-model-calls');
  await expect(entry).toBeVisible({ timeout: 45_000 });
  await entry.click();
  const explorer = page.getByTestId('model-call-explorer');
  await explorer.getByLabel('Project').selectOption(project);
  await explorer.getByLabel('From (UTC)').fill(from);
  await explorer.getByLabel('Until (UTC)').fill(until);
  await explorer.getByRole('button', { name: 'Apply filters' }).click();
  await expect(explorer.getByLabel('Window totals')).toContainText('19,774');
  await expect(explorer.getByLabel('Window totals')).toContainText('2,639,640,822');
  await expect(explorer.getByLabel('Window totals')).toContainText('4,592');
  await expect(explorer.getByLabel('Window totals')).toContainText('924');
  await expect(explorer.getByLabel('Window totals')).toContainText('Known tokens');
  await expect(explorer.getByText('2,639,640,822 known tokens unpriced')).toBeVisible();
  await expect(explorer.getByText('0 responses with incomplete token totals')).toBeVisible();

  await explorer.getByLabel('Card key').fill('AGT-4249');
  await explorer.getByRole('button', { name: 'Apply filters' }).click();
  await expect(explorer.getByRole('button', { name: /^AGT-/ })).toHaveCount(1);
  await explorer.getByRole('button', { name: /^AGT-4249/ }).click();
  const run = explorer.getByRole('button', { name: /^Run 1 / });
  await run.click();
  await explorer.getByRole('button', { name: /^Response 1 / }).click();
  const detail = explorer.getByRole('region', { name: 'Response detail' });
  await expect(detail).toContainText('response time observed');
  await expect(detail).toContainText('codex response record');
  await expect(detail).toContainText('inferred export turn join');
  await expect(detail).toContainText('Unknown');
  await expect(detail.getByRole('link', { name: 'Source card evidence' })).toBeVisible();

  const group = await (await get(`${callsPath(project)}/query?${windowQuery}&card=AGT-4249&run=1`)).json();
  const id = group.responses.find((response: { ordinal: number }) => response.ordinal === 1).id;
  const other = await (await get(`${callsPath(otherProject)}/query?${windowQuery}`)).json();
  expect(other.totals.calls).toBe(0);
  expect((await get(`${callsPath(otherProject)}/${id}`)).status()).toBe(404);
  for (const target of [`query?${windowQuery}`, id]) {
    const response = await request.get(`${source}${callsPath(project)}/${target}`, {
      headers: { ...headers, 'X-Studio-Session-Token': restrictedSession! },
    });
    expect(response.status()).toBe(403);
  }

  const results = process.env.JOB_RESULTS_DIR ?? 'test-results';
  mkdirSync(results, { recursive: true });
  for (const [device, viewport] of [
    ['desktop', { width: 1440, height: 900 }],
    ['phone', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await detail.getByRole('heading', { name: 'Response 1' }).scrollIntoViewIfNeeded();
      expect(await explorer.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await page.screenshot({ path: join(results, `model-calls-${device}-${theme}--real.png`) });
    }
  }
  expect(unexpectedErrors).toEqual([]);
});

test('Model Calls shows a priced creation response alongside unsplit coverage', async ({ page }) => {
  const projectId = 'creation-project';
  const card = 'AGT-42';
  const run = '2147483647';
  const responseId = 'mc_' + 'a'.repeat(64);
  const totals = {
    calls: 1, tokens: 1100, waits: 0, statusChecks: 0, freshInput: 1000, cachedInput: 0,
    unclassifiedInput: 0, output: 100, pricedCalls: 1, unpricedTokens: 0, missingUsage: 0, listUsd: 0.0045,
  };
  await page.route('**/api/v1/projects', route => route.fulfill({
    json: [{ id: projectId, displayName: 'Creation ledger', shortCode: 'AGT', archived: false, sourceType: 'server' }],
  }));
  await page.route('**/api/v1/projects/*/model-calls/*', async route => {
    const url = new URL(route.request().url());
    const happenedAtMs = Date.parse(from + 'Z');
    if (url.pathname.endsWith('/' + responseId)) {
      await route.fulfill({ json: {
        ordinal: 1, happenedAtMs, timestampBasis: 'process-end-observed', usageBasis: 'claude-message-response',
        linkBasis: 'creation-correlation', kind: 'unknown', model: 'claude-sonnet-4-5', reasoningLevel: 'low',
        serviceTier: 'standard', promptTokens: 1000, freshInput: 1000, cachedInput: 0, output: 100, reasoning: null,
        priceStatus: 'priced', listUsd: totals.listUsd, usageRevision: 1, sourceCardUrl: '/api/v1/cards/AGT-42/artifacts',
        oneShotSource: { step: 'auto-tag', hostId: 'runner-host', outcome: 'completed', template: 'auto-tag.md' },
      } });
      return;
    }
    const selectedCard = url.searchParams.get('card');
    const selectedRun = url.searchParams.get('run');
    await route.fulfill({ json: {
      totals, other: null, nextCursor: null, oneShotCoverage: { turnReceipts: 1, usageGaps: 0 },
      groups: selectedRun ? [] : [selectedCard ? { key: run, label: 'One-shots', totals } : { key: card, totals }],
      responses: selectedRun ? [
        { id: responseId, ordinal: 1, happenedAtMs, kind: 'unknown', tokens: totals.tokens, priceStatus: 'priced' },
      ] : [],
    } });
  });

  await page.goto('/#/workspace/settings/tokens');
  await page.getByTestId('token-usage-nav-model-calls').click();
  const explorer = page.getByTestId('model-call-explorer');
  await explorer.getByLabel('Project').selectOption(projectId);
  await explorer.getByLabel('From (UTC)').fill(from);
  await explorer.getByLabel('Until (UTC)').fill(until);
  await explorer.getByRole('button', { name: 'Apply filters' }).click();
  await expect(explorer.getByLabel('Window totals')).toContainText('$0.0045');
  await expect(explorer.getByText('1 unsplit turn receipts')).toBeVisible();
  await explorer.getByRole('button', { name: /^AGT-42 / }).click();
  await explorer.getByRole('button', { name: /^One-shots / }).click();
  await explorer.getByRole('button', { name: /^Response 1 / }).click();
  const detail = explorer.getByRole('region', { name: 'Response detail' });
  await expect(detail).toContainText('creation correlation');
  await expect(detail).toContainText('runner-host');
  await expect(detail).toContainText('auto-tag.md');
  await expect(detail).toContainText('$0.0045');

  const results = process.env.JOB_RESULTS_DIR ?? 'test-results';
  mkdirSync(results, { recursive: true });
  for (const [device, viewport] of [
    ['desktop', { width: 1440, height: 900 }],
    ['phone', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await detail.scrollIntoViewIfNeeded();
      expect(await explorer.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await page.screenshot({ path: join(results, `one-shot-creation-${device}-${theme}.png`) });
    }
  }
});

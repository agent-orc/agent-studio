import { expect, test } from '@playwright/test';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

/**
 * AGT-2903: the Codex picker leads with GPT-6.2, prices each model from the
 * TokenEconomy cost API, and states a mapped thinking level visibly. The
 * catalogue, recommendation, and price endpoints are mocked so the spec needs
 * no live codex-cli.
 */
const codexModels = [
  { id: 'gpt-6.2-sol', label: 'GPT-6.2 Sol', multiplier: null, vendor: 'openai', isDefault: true, available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], defaultThinkingLevel: 'medium' },
  { id: 'gpt-6.2-astra', label: 'GPT-6.2 Astra', multiplier: null, vendor: 'openai', isDefault: false, available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], defaultThinkingLevel: 'medium' },
  { id: 'gpt-6.1-sol', label: 'GPT-6.1 Sol', multiplier: null, vendor: 'openai', isDefault: false, available: true,
    thinkingLevels: ['minimal', 'low', 'medium', 'high', 'xhigh'], defaultThinkingLevel: 'xhigh' },
  { id: 'gpt-5.6-sol', label: 'GPT-5.6 Sol', multiplier: null, vendor: 'openai', isDefault: false, available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], defaultThinkingLevel: 'medium' },
  { id: 'gpt-6-sol', label: 'GPT-6 Sol', multiplier: null, vendor: 'openai', isDefault: false, available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], defaultThinkingLevel: 'medium' },
  { id: 'gpt-6-luna', label: 'GPT-6 Luna', multiplier: null, vendor: 'openai', isDefault: false, available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max'], defaultThinkingLevel: 'medium' },
  { id: 'gpt-5.6-terra', label: 'GPT-5.6 Terra', multiplier: null, vendor: 'openai', isDefault: false, available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], defaultThinkingLevel: 'medium' },
];

const prices: Record<string, [number, number, number]> = {
  'gpt-6.2-sol': [2, 0.1, 10],
  'gpt-6.2-astra': [8, 0.4, 40],
  'gpt-6.1-sol': [2, 0.1, 10],
  'gpt-6-sol': [2, 0.2, 10],
  'gpt-6-luna': [0.1, 0.01, 0.5],
  'gpt-5.6-sol': [4, 0.4, 20],
  'gpt-5.6-terra': [2, 0.2, 12],
};

const emptyBoard = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
  failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [],
  escalated: [], completed: [], archive: [],
};
const projectName = 'GPT-6 Fixture';
const watchPath = 'C:/fixtures/gpt6-picker';
const project = {
  id: 'PROJ-GPT6', displayName: projectName, shortCode: 'GPT', workspaceId: 'ws-gpt6',
  color: null, cliDefault: 'codex', modelDefault: null, sortOrder: 0,
  storageLocation: watchPath, repositoryPath: null, rootPath: null,
  repositoryUrl: null, urls: [], archived: false, createdAt: '2026-09-25T00:00:00Z',
};

test.describe('GPT-6 model picker', () => {
  test.describe.configure({ timeout: 120_000 });
  test.beforeEach(async ({ page }) => {
    await page.addInitScript((name) => {
      localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
        v: 1, tabs: [{ kind: 'board', projectName: name }], activeKey: `board:${name}`,
      }));
    }, projectName);
    await page.route('**/api/**', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }));
    await page.route('**/api/operator/coding-capacity*', (route) =>
      route.fulfill({ json: { projects: [], fleet: null } }));
    await page.route('**/api/v1/management/credential-inventory*', (route) =>
      route.fulfill({ json: { items: [] } }));
    await page.route('**/api/workspaces/ws-gpt6/quota/admission*', (route) =>
      route.fulfill({ json: { workspaceId: 'ws-gpt6', projects: [],
        workspace: { status: 'ok', codingAllowed: true, hostingAllowed: true, limited: false } } }));
    await page.route('**/api/v1/studio/auth/status', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: JSON.stringify({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null }) }));
    await page.route('**/api/v1/workspaces*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify([{
        id: 'ws-gpt6', displayName: 'GPT-6 Workspace', sortOrder: 0, isDefault: true,
        color: null, createdAt: '2026-09-25T00:00:00Z', projects: [project],
      }]) }));
    await page.route('**/api/v1/projects*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify([project]) }));
    await page.route('**/api/watch-paths*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify([{
        name: projectName, path: watchPath, rootPath: watchPath, repositoryPath: watchPath,
      }]) }));
    await page.route('**/api/projects/*/workbenches*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: JSON.stringify({ projectName, items: [] }) }));
    await page.route('**/api/v1/studio/runner/status*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: '{"projects":{}}' }));
    await page.route('**/api/v1/studio/board*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(emptyBoard) }));
    await page.route('**/api/tasks/archive*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: '{"items":[],"total":0,"offset":0,"limit":50}' }));
    await page.route('**/api/cli/quota*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: '{"at":"2026-09-25T00:00:00Z","ttlSeconds":600,"snapshots":[]}' }));
    await page.route('**/api/cli/usage*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: '{"at":"2026-09-25T00:00:00Z","sessions":[]}' }));
    await page.route('**/api/environment*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: '{"isDev":false,"devTools":{}}' }));
    await page.route('**/api/usage/cockpit*', (route) => {
      const calendar = {
        timeZone: 'UTC', weekStart: 1, dayStartUtc: '2026-09-25T00:00:00Z',
        dayEndUtc: '2026-09-26T00:00:00Z', weekStartUtc: '2026-09-21T00:00:00Z',
        weekEndUtc: '2026-09-28T00:00:00Z',
      };
      const unavailable = { status: 'unavailable', observedAt: null, ttlSeconds: null };
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        snapshotVersion: 1, workspaceId: 'ws-gpt6', timeZone: 'UTC', weekStart: 1,
        generatedAt: '2026-09-25T00:00:00Z', calendar, clis: [],
        cost: { currency: 'USD', calendar, todayUsd: null, weekUsd: null, projects: [],
          coverage: unavailable, pricingVersion: 'fixture', normalizationVersion: 'fixture',
          ledgerEndpointTemplate: '' },
        runs: [], slots: [], sources: {},
      }) });
    });
    await page.route('**/hubs/v1/studio/negotiate*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        negotiateVersion: 1, connectionId: 'gpt6-picker', connectionToken: 'gpt6-picker',
        availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
      }) }));
    await page.routeWebSocket('**/hubs/v1/studio**', (socket) => {
      socket.onMessage((message) => {
        if (typeof message === 'string' && message.includes('"protocol"')) socket.send('{}\u001e');
      });
    });
    await page.route('**/api/crash-recovery/pending', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: '{"pending":[]}' }));
    await page.route('**/api/cli/codex/models*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: JSON.stringify({ models: codexModels, source: 'execution-hosts', fetchedAt: new Date().toISOString() }) }));
    await page.route('**/api/cli/model-routing/recommendation?*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        policyVersion: '2026-11-28', policyWikiPath: 'docs/system/domains/model-routing-policy.md',
        taskType: 'feature', tier: 'sol-medium', model: 'gpt-6.2-sol', thinkingLevel: 'medium', score: 51,
        economyMode: false, economyDowngraded: false, correctnessFloorTier: null,
        reason: 'feature default', estimatedSavingsPercent: 0,
      }) }));
    await page.route('**/api/token-pricing/calculate', async (route) => {
      const body = route.request().postDataJSON() as { items: { model: string }[] };
      const items = body.items.map(({ model }) => {
        const price = prices[model];
        return {
          model, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0,
          calculatedAt: new Date().toISOString(),
          estimate: {
            inputUsd: 0, outputUsd: 0, cacheReadUsd: 0, cacheWriteUsd: 0, total: 0, modelId: model,
            modelKnown: Boolean(price), status: price ? 'priced' : 'unknownModel',
            priceBasis: price ? {
              inputPerMillion: price[0], cacheReadPerMillion: price[1], outputPerMillion: price[2],
              cacheWritePerMillion: price[0], currency: 'USD', validFrom: '2026-09-22T00:00:00Z',
              source: 'mock', note: null, unconfirmed: false,
            } : null,
          },
        };
      });
      await route.fulfill({ status: 200, contentType: 'application/json',
        body: JSON.stringify({ items, provider: 'TokenEconomy' }) });
    });
  });

  test('shows the GPT-6.2 Sol and medium defaults and TokenEconomy prices', async ({ page }, testInfo) => {
    await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 30_000 });
    await page.getByRole('region', { name: 'Ready cards' }).getByTestId('lane-add-task').click({ timeout: 45_000 });
    await page.getByTestId('create-agent').click({ timeout: 30_000 });
    await page.getByTestId('create-agent-picker-cli-codex').click();

    const pills = page.getByTestId('create-agent-picker-model-pills');
    await expect(pills.getByTestId('create-agent-picker-model-gpt-6.2-sol')).toHaveAttribute('aria-checked', 'true');
    await expect(page.getByTestId('create-agent-picker-thinking-medium')).toHaveAttribute('aria-checked', 'true');
    const order = await pills.locator('[data-testid^="create-agent-picker-model-gpt"]').evaluateAll(
      (nodes) => nodes.map((node) => node.getAttribute('data-testid')!.replace('create-agent-picker-model-', '')));
    expect(order.slice(0, 2).sort()).toEqual(['gpt-6.2-astra', 'gpt-6.2-sol']);
    await expect(page.getByTestId('create-agent-picker-older-heading')).toBeVisible();
    await expect(page.getByTestId('create-agent-picker-price-gpt-6.2-sol')).toHaveText('$2 / $10');
    await expect(page.getByTestId('create-agent-picker-price-gpt-6.2-astra')).toHaveText('$8 / $40');

    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const path = join(process.env.JOB_RESULTS_DIR ?? '../results', `gpt6-model-picker-${theme}--mocked.png`);
      await page.locator('[data-testid="create-agent-picker-model-pills"]').screenshot({ path });
      await testInfo.attach(`gpt6-model-picker-${theme}`, { path, contentType: 'image/png' });
    }
  });

  test('leaves Codex automatic when Sol is unavailable and Astra is offered', async ({ page }, testInfo) => {
    await page.route('**/api/cli/codex/models*', (route) => route.fulfill({ json: {
      models: codexModels.map((model) => model.isDefault
        ? { ...model, available: false, availabilityNote: 'No active execution host advertises this model.' }
        : model),
      source: 'execution-hosts',
      fetchedAt: new Date().toISOString(),
    } }));
    await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 30_000 });
    await page.getByRole('region', { name: 'Ready cards' }).getByTestId('lane-add-task').click({ timeout: 45_000 });
    await page.getByTestId('create-agent').click({ timeout: 30_000 });

    const pills = page.getByTestId('create-agent-picker-model-pills');
    const sol = pills.getByTestId('create-agent-picker-model-gpt-6.2-sol');
    await expect(sol).toBeDisabled();
    await expect(sol).toHaveAttribute('aria-checked', 'false');
    await page.getByTestId('create-agent-picker-cli-claude').click();
    await page.getByTestId('create-agent-picker-cli-codex').click();
    await expect(sol).toHaveAttribute('aria-checked', 'false');
    await expect(pills.getByTestId('create-agent-picker-model-gpt-6.2-astra')).toHaveAttribute('aria-checked', 'false');
    await expect(pills.getByTestId('create-agent-picker-model-default')).toHaveAttribute('aria-checked', 'true');

    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const path = join(process.env.JOB_RESULTS_DIR ?? '../results', `gpt62-sol-unavailable-${theme}--mocked.png`);
      await pills.screenshot({ path });
      await testInfo.attach(`gpt62-sol-unavailable-${theme}`, { path, contentType: 'image/png' });
    }
  });

  test('clears an automatic route when the picker refresh removes its model', async ({ page }, testInfo) => {
    await page.route('**/api/cli/codex/models?refresh=true', (route) => route.fulfill({ json: {
      models: codexModels.filter((model) => !model.isDefault),
      source: 'execution-hosts',
      fetchedAt: new Date().toISOString(),
    } }));
    await page.route('**/api/tasks', (route) => route.fulfill({ json: { id: 'AGT-created' } }));
    await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 30_000 });
    await page.getByRole('region', { name: 'Ready cards' }).getByTestId('lane-add-task').click({ timeout: 45_000 });
    await page.getByTestId('create-title').fill('Create using policy');
    const agent = page.getByTestId('create-agent');
    await expect(agent).toHaveAttribute('data-model', 'gpt-6.2-sol');
    await agent.click();
    await expect(page.getByTestId('create-agent-picker-model-gpt-6.2-sol')).toHaveCount(0);
    await expect(page.getByTestId('create-agent-picker-model-gpt-6.2-astra')).toBeEnabled();
    await expect(page.getByTestId('create-agent-picker-model-default')).toHaveAttribute('aria-checked', 'true');
    await page.getByTestId('create-agent-picker-cancel').click();
    await expect(agent).toContainText('Policy default');

    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const path = join(process.env.JOB_RESULTS_DIR ?? '../results', `gpt62-removed-policy-default-${theme}--mocked.png`);
      await agent.screenshot({ path });
      await testInfo.attach(`gpt62-removed-policy-default-${theme}`, { path, contentType: 'image/png' });
    }
    const submitted = page.waitForRequest((req) =>
      req.method() === 'POST' && new URL(req.url()).pathname === '/api/tasks');
    await page.getByTestId('create-submit').click();
    const body = (await submitted).postDataJSON();
    expect(body).toMatchObject({ cliType: 'codex', modelExplicit: false, thinkingLevelExplicit: false });
    expect(body).not.toHaveProperty('model');
    expect(body).not.toHaveProperty('thinkingLevel');
  });

  test('reports a project migration that failed every pinned card update', async ({ page }, testInfo) => {
    const id = 'AGT-fail';
    const card = {
      id, taskKey: `${watchPath}::${id}`, title: 'Pinned migration fixture',
      state: '2-ready', order: 1, agent: 'codex', cliType: 'codex',
      createdAt: '2026-09-25T00:00:00Z', lastActivity: '2026-09-25T00:00:00Z',
      watchPath, projectName, folderPath: `${watchPath}/2-ready/${id}`,
      model: 'gpt-6.1-sol', modelExplicit: true, thinkingLevel: 'minimal',
      sessionName: null, useOwnSession: null, lastUsage: null,
      execution: null, commit: null, commits: [], ownerClientId: 'local-default',
      tags: [], pendingIntent: null, autoLoop: null, summaryState: null,
    };
    await page.route('**/api/v1/studio/board*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: JSON.stringify({ ...emptyBoard, ready: [card] }) }));
    await page.route('**/api/cli/model-migrations*', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        version: 'fixture', wikiPath: '', migrations: [{
          from: 'gpt-6.1-sol', to: 'gpt-6.2-sol', family: 'gpt-sol', safeAuto: true,
          reason: 'Owner-approved preference upgrade.',
        }],
      }) }));
    await page.route('**/api/projects/*/model-migrations/apply', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        from: 'gpt-6.1-sol', to: 'gpt-6.2-sol', updatedTaskIds: [], failedTaskIds: [id],
      }) }));

    await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 30_000 });
    await page.getByTestId('task-card-model-migration-dot').click({ timeout: 30_000 });
    await expect(page.getByTestId('task-card-model-migration-target-level'))
      .toHaveText('Level minimal is not offered by gpt-6.2-sol; runs at low.');
    await page.getByTestId('task-card-model-migration-apply-project').click();
    await expect(page.getByText(`0 cards updated to gpt-6.2-sol; 1 failed (${id}).`)).toBeVisible();
    await expect(page.getByText('Model updated to gpt-6.2-sol on 0 cards.')).toHaveCount(0);

    const path = join(process.env.JOB_RESULTS_DIR ?? '../results', 'gpt6-project-migration-failed--mocked.png');
    await page.screenshot({ path });
    await testInfo.attach('gpt6-project-migration-failed', { path, contentType: 'image/png' });
  });

  test('shows the Claude migration effort and the Haiku 5.5 CLI floor', async ({ page }, testInfo) => {
    const id = 'AGT-haiku';
    const from = 'claude-haiku-4-5';
    const to = 'claude-haiku-5-5';
    const card = {
      id, taskKey: `${watchPath}::${id}`, title: 'Pinned Haiku step',
      state: '2-ready', order: 1, agent: 'claude', cliType: 'claude', model: from,
      modelExplicit: true, thinkingLevel: 'medium', pinMode: 'hard', watchPath, projectName,
      folderPath: `${watchPath}/2-ready/${id}`, tags: [], commits: [],
    };
    await page.route('**/api/v1/studio/board*', (route) =>
      route.fulfill({ json: { ...emptyBoard, ready: [card] } }));
    await page.route('**/api/cli/claude/models*', (route) => route.fulfill({ json: {
      source: 'execution-hosts', fetchedAt: new Date().toISOString(),
      models: [
        { id: from, label: 'Claude Haiku 4.5', vendor: 'anthropic', available: true, isDefault: true },
        { id: to, label: 'Claude Haiku 5.5', vendor: 'anthropic', available: false, isDefault: false,
          availabilityNote: 'Needs Claude Code 2.1.293 or newer on an execution host.' },
      ],
    } }));
    await page.route('**/api/cli/model-migrations*', (route) => route.fulfill({ json: {
      version: 'fixture', wikiPath: '', migrations: [{
        from, to, family: 'claude-haiku', safeAuto: false, thinkingLevel: 'low',
        reason: 'Start with low effort for bounded steps and verify the result.',
      }],
    } }));

    await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 30_000 });
    await page.getByTestId('task-card-model-migration-dot').click({ timeout: 30_000 });
    await expect(page.getByTestId('task-card-model-migration-target-level')).toHaveText('Sets effort to low.');
    await expect(page.getByTestId('task-card-model-migration-target-unavailable')).toContainText('2.1.293');
    await expect(page.getByTestId('task-card-model-migration-apply')).toBeDisabled();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const path = join(process.env.JOB_RESULTS_DIR ?? '../results', `claude-haiku-migration-${theme}--mocked.png`);
      await page.getByTestId('task-card-model-migration-panel').screenshot({ path });
      await testInfo.attach(`claude-haiku-migration-${theme}`, { path, contentType: 'image/png' });
    }
    await page.keyboard.press('Escape');
    await page.getByRole('region', { name: 'Ready cards' }).getByTestId('lane-add-task').click();
    await page.getByTestId('create-agent').click();
    await page.getByTestId('create-agent-picker-cli-claude').click();
    const pills = page.getByTestId('create-agent-picker-model-pills');
    await expect(pills.getByTestId(`create-agent-picker-model-${to}`)).toBeDisabled();
    await expect(pills.getByTestId(`create-agent-picker-model-${from}`)).toBeEnabled();
  });
});

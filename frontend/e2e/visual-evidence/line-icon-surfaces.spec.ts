import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import * as path from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { installStreamedTurnBridge } from '../helpers/streamed-chat-turns';
import { openPane, openPipeline } from '../helpers/task-panes';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5427: the card detail, the chat, Settings > Workspaces and a project page
 * draw line icons and show no emoji. Fully mocked, both themes at 1440 x 900.
 */

const PROJECT = 'line-icons';
const STORAGE = '/fixtures/line-icons';
const ID = 'li-7';
const THEMES = ['light', 'dark'] as const;
const EMOJI = /\p{Emoji_Presentation}|\uFE0F/u;
const RESULTS_DIR = process.env.JOB_RESULTS_DIR?.trim()
  ? path.resolve(process.env.JOB_RESULTS_DIR)
  : path.resolve('test-results', 'line-icon-surfaces');

const at = (minute: number) => `2026-12-20T07:${String(minute).padStart(2, '0')}:00Z`;

const TASK = {
  id: ID, key: 'LI-7', displayKey: 'LI-7', taskKey: `${STORAGE}::${ID}`, title: 'Approve the release notes for December',
  state: '6-completed', mode: 'planning', taskType: 'feature', order: 1, agent: 'codex', cliType: 'codex',
  model: 'gpt-5-codex', createdAt: at(0), enteredLaneAt: at(40), lastActivity: at(40), watchPath: STORAGE,
  projectName: PROJECT, folderPath: `${STORAGE}/tasks/LI-7`, sessionName: null, useOwnSession: null, lastUsage: null,
  execution: null, commit: null, commits: [], ownerClientId: 'local-default', tags: [],
  references: { dependsOn: [], relatedTo: [], blockedBy: [], supersedes: [] },
};

const DETAIL = {
  info: TASK,
  promptMarkdown: '# Release notes\n\nSummarize the December changes.',
  promptHistory: [], titleHistory: [], contextUsage: null, log: [], reviewEvidence: [],
  statusMarkdown: '# Status\n\n- Result: Success\n- Duration: 4 min\n\n## Overview\n\n- Problem: December had no release notes.\n'
    + '- Solution: The notes list every shipped change.\n\n## What Was Done\n\n- Wrote the release notes.\n',
  summaryState: { status: 'ready', startedAt: at(38), finishedAt: at(39), errorMessage: null, bytesWritten: 256 },
};

const STEPS = [
  { id: 'core-agent-run', displayName: 'Agent run', kind: 'core', status: 'passed' },
  { id: 'aspect-code-quality', displayName: 'Code quality', kind: 'aspect', status: 'failed' },
  { id: 'aspect-tests', displayName: 'Tests', kind: 'aspect', status: 'passed' },
  { id: 'post-task-spawner', displayName: 'Follow-up cards', kind: 'orchestrator', status: 'skipped' },
];
const definitions = STEPS.map(({ id, displayName, kind }) =>
  ({ id, displayName, kind, runMode: 'sequential', dependsOn: [], idempotent: true, stub: false }));
const PIPELINE = {
  pipeline: { id: 'standard', displayName: 'Standard', version: 1, pre: [], core: definitions.slice(0, 1), post: definitions.slice(1), allSteps: definitions },
  execution: {
    pipelineId: 'standard', pipelineVersion: 1, jobId: ID, project: PROJECT, startedAt: at(1), completedAt: at(30), attempt: 1, previousAttempts: [],
    steps: STEPS.map(({ id, kind, status }) => ({ stepId: id, kind, status, startedAt: at(1), completedAt: at(5), durationMs: 240_000,
      inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheCreationTokens: 0 })),
  },
  cost: { steps: [], totalTokens: 0, totalCostUsd: 0, anyModelUnknown: false }, config: {},
};

const BOARD = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
  autoReview: [], humanReview: [], escalated: [], review: [], completed: [TASK], archive: [],
};

async function installShell(page: Page): Promise<string[]> {
  const errors: string[] = [];
  page.on('pageerror', (error) => errors.push(error.stack ?? error.message));
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.route('**/hubs/v1/studio/negotiate**', (route) => route.fulfill({ json: {
    connectionId: 'line-icons', connectionToken: 'line-icons', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', (socket) => {
    socket.onMessage((message) => {
      if (message.toString().includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  // Playwright matches the newest route first, so the catch-all comes first.
  await page.route('**/api/**', (route) => route.fulfill({ json: [] }));
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: STORAGE, workspaces: true });
  const answers: [string | RegExp, unknown][] = [
    ['**/update/status', { phase: 'idle', isRunning: false, behindBy: 0 }],
    ['**/api/crash-recovery/pending', { pending: [] }],
    ['**/api/v1/studio/board**', BOARD],
    [/\/api\/tasks(\?|$)/, [TASK]],
    ['**/api/watch-paths**', [{ name: PROJECT, path: STORAGE, rootPath: STORAGE, repositoryPath: STORAGE }]],
    ['**/api/environment**', { isDev: false, devTools: {} }],
    ['**/api/projects/settings**', {}],
    [/\/api\/projects\/[^/]+\/milestones(\?|$)/, fixtureMilestoneList([])],
    [/\/api\/projects\/[^/]+\/workbenches(\?|$)/, { projectName: PROJECT, includesHistory: false, count: 0, items: [] }],
    ['**/api/operator/attention', { items: [] }],
    ['**/api/operator/backups', { state: 'ok', warnings: [], offHost: {} }],
    ['**/api/workbenches*', { items: [], count: 0 }],
    ['**/api/clients', [{ id: 'local-default', displayName: 'Local', kind: 'agent-instance' }]],
    [/\/api\/clients\/[^/]+\/telemetry/, { points: [], findings: [], window: '14d' }],
    ['**/api/cli/quota**', { at: at(0), ttlSeconds: 600, snapshots: [] }],
    [/\/api\/cli\/(claude|codex|gemini)\/models/, { models: [], source: 'fixture' }],
    [/\/orchestrator-chat\/recipient(\?|$)/, { candidates: [], unavailable: [] }],
    ['**/orchestrator-chat/follow-ups', { items: [] }],
    ['**/api/v1/studio/orchestrator/sessions', { sessions: [] }],
    ['**/api/v1/studio/orchestrator/context/**', { contextKey: `project:${PROJECT}`, capturedAt: at(0), digest: 'health: ok', sources: [] }],
    ['**/api/orchestrator/sessions/chat-model**', { contextKey: `project:${PROJECT}`, override: null }],
    ['**/api/tasks/reference-status', { items: [] }],
    ['**/api/projects/*/security/reviews', { reviews: [] }],
    ['**/api/projects/*/security/baseline', { exists: false }],
    ['**/api/projects/*/dossier-item-references', { projectName: PROJECT, dossiers: [], prefixes: {}, ambiguousPrefixes: [] }],
    ['**/api/cli/usage**', { at: at(0), sessions: [] }],
    ['**/api/runner/orchestrator-feed**', { entries: [], generatedAtUtc: at(0) }],
    [/\/api\/v1\/studio\/runner\/status(\?|$)/, { projects: {} }],
    [new RegExp(`/api/v1/projects/[^/]+/tasks/${ID}(\\?|$)`), DETAIL],
    [new RegExp(`/api/tasks/${ID}/pipeline(\\?|$)`), PIPELINE],
    [new RegExp(`/api/tasks/${ID}/runs(\\?|$)`), { runs: [], runnerEvents: [] }],
    [new RegExp(`/api/tasks/${ID}/session-events(\\?|$)`), { events: [], sessionChain: [] }],
    [new RegExp(`/api/tasks/${ID}/claude-session(\\?|$)`), null],
    [new RegExp(`/api/tasks/${ID}/plan(\\?|$)`), { hasPlan: false }],
    [new RegExp(`/api/tasks/${ID}/artifacts(\\?|$)`), { jobId: ID, files: [] }],
  ];
  for (const [url, body] of answers) await page.route(url, (route) => route.fulfill({ json: body }));
  return errors;
}

/** Visible text of a surface without the `cac-*` elements of the chat package, which draws its own symbols. */
function studioText(surface: Locator): Promise<string> {
  return surface.evaluate((root) => {
    const texts: string[] = [];
    const walk = (node: Node): void => {
      if (node instanceof Text) texts.push(node.data);
      else if (node instanceof Element && !node.localName.startsWith('cac-') && getComputedStyle(node).display !== 'none') {
        node.childNodes.forEach(walk);
      }
    };
    walk(root);
    return texts.join(' ');
  });
}

/** Captures the page in both themes and checks that the surface shows no emoji of Studio. */
async function capture(page: Page, surface: Locator, name: string): Promise<void> {
  for (const theme of THEMES) {
    await setTheme(page, theme);
    await expect(surface).toBeVisible();
    expect(await studioText(surface)).not.toMatch(EMOJI);
    await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    await page.screenshot({ path: path.join(RESULTS_DIR, `${name}-1440-${theme}--mocked.png`) });
  }
}

test.beforeAll(() => mkdirSync(RESULTS_DIR, { recursive: true }));

test('the card detail draws its mode, copy button and pipeline steps as line icons', async ({ page }) => {
  const errors = await installShell(page);
  await page.goto(`/?job=${ID}&watchPath=${encodeURIComponent(STORAGE)}`);
  await openPane(page, 'result');
  await page.getByTestId('full-result').click();
  await expect(page.getByTestId('detail-mode-badge').locator('app-icon[data-icon="clipboard-list"]')).toBeVisible();
  const copy = page.getByTestId('protocol-copy-markdown');
  await expect(copy).toHaveAccessibleName('Copy protocol markdown');
  await expect(copy.locator('app-icon[data-icon="clipboard-list"]')).toBeVisible();
  await capture(page, page.getByTestId('detail-panes'), 'card-detail-protocol');

  await openPipeline(page);
  for (const [id, icon] of [['core-agent-run', 'check-circle'], ['aspect-code-quality', 'alert-triangle']]) {
    await expect(page.locator(`[data-step-id="${id}"]`).getByTestId('overview-pipeline-step-status')
      .locator(`app-icon[data-icon="${icon}"]`)).toBeVisible();
  }
  await capture(page, page.getByTestId('detail-panes'), 'card-detail-pipeline');
  expect(errors).toEqual([]);
});

test('Settings > Workspaces names its colour buttons and draws a palette', async ({ page }) => {
  const errors = await installShell(page);
  await page.goto('/#/workspace/settings/workspaces');
  const management = page.getByTestId('workspace-management');
  await expect(management).toBeVisible({ timeout: 20_000 });
  const color = management.getByTestId('settings-workspace-edit-color').first();
  await expect(color).toHaveAccessibleName('Set color');
  await expect(color.locator('app-icon[data-icon="palette"]')).toBeVisible();
  await capture(page, management, 'settings-workspaces');
  expect(errors).toEqual([]);
});

test('a project page shows its panel without emoji', async ({ page }) => {
  const errors = await installShell(page);
  await page.goto('/#/projects/PROJ-001/security');
  const shell = page.getByTestId('project-shell');
  await expect(shell).toBeVisible({ timeout: 20_000 });
  await expect(page.getByTestId('security-panel').or(page.getByTestId('project-security-section')).first()).toBeVisible();
  await capture(page, shell, 'project-page-security');
  expect(errors).toEqual([]);
});

test('the chat shows its context and composer without emoji', async ({ page }) => {
  const errors = await installShell(page);
  await page.route('**/api/runner/orchestrator-chat/model-allow-list', (route) => route.fulfill({ json: {
    entries: [{ cliType: 'claude', models: ['claude-sonnet-5'], thinkingLevels: [] }],
    default: { cliType: 'claude', model: 'claude-sonnet-5', thinkingLevel: null },
  } }));
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, (route) => route.fulfill({ json: { project: PROJECT, turns: [
    { id: 'u-1', ts: at(1), role: 'user', text: 'Which cards wait for me?' },
    { id: 'o-1', ts: at(2), role: 'orchestrator', text: 'One card waits for you: LI-7.' },
  ] } }));
  await installStreamedTurnBridge(page);
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  const sheet = page.getByTestId('orch-side-sheet');
  await expect(page.getByTestId('orch-side-sheet-toggle').or(sheet).first()).toBeVisible();
  if (!(await sheet.isVisible())) await page.getByTestId('orch-side-sheet-toggle').click();
  await expect(sheet).toContainText('One card waits for you');
  await capture(page, sheet, 'chat');
  expect(errors).toEqual([]);
});

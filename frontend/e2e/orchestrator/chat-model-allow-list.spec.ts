import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installOrchestratorChatBootstrap } from '../helpers/orchestrator-chat-bootstrap';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { installStreamedTurnBridge } from '../helpers/streamed-chat-turns';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

/**
 * CH-10 (decision CH-D4, update of 19 December 2026): the composer picker
 * offers what the backend chat model allow-list allows, starting on the
 * Claude default, and a turn that ran another model than the configured one
 * names both. Every API route is stubbed, so the spec needs no model.
 */

const PROJECT = 'allow-list-fixture';

const ALLOW_LIST = {
  entries: [
    { cliType: 'claude', models: ['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-haiku-5-5', 'claude-fable-5-2'],
      thinkingLevels: ['low', 'medium', 'high'] },
    { cliType: 'codex', models: ['gpt-6.2-sol', 'gpt-6.1-sol', 'gpt-6-astra', 'gpt-6-luna'],
      thinkingLevels: ['low', 'medium', 'high'] },
    { cliType: 'gemini', models: ['gemini-4-hydrogen-low', 'gemini-4-carbon-low', 'gemini-4-neon-low'], thinkingLevels: [] },
  ],
  default: { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' },
};

const CLAUDE_CATALOGUE = [
  { id: 'claude-opus-5-5', label: 'Claude Opus 5.5', isDefault: true, available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max'], defaultThinkingLevel: 'high' },
  { id: 'claude-haiku-5-5', label: 'Claude Haiku 5.5', available: true,
    thinkingLevels: ['low', 'medium', 'high'], defaultThinkingLevel: 'high' },
  { id: 'claude-opus-4-8', label: 'Claude Opus 4.8', available: true,
    thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max'], defaultThinkingLevel: 'high' },
];

const turns = [
  { id: 'u-1', ts: '2026-12-19T10:00:00Z', role: 'user', text: 'Summarise the open release blockers.' },
  { id: 'reply-1', ts: '2026-12-19T10:00:04Z', role: 'orchestrator',
    text: 'Codex was out of quota, so a Claude model answered: two blockers remain, both in review.',
    model: 'claude-haiku-5-5', cliType: 'claude', configuredModel: 'gpt-6.2-sol',
    metadata: { model: 'claude-haiku-5-5', effort: 'low', host: 'workstation',
      queuedAt: '2026-12-19T10:00:00Z', startedAt: '2026-12-19T10:00:01Z', finishedAt: '2026-12-19T10:00:04Z' } },
];

async function installTranscript(page: Page) {
  await installOrchestratorChatBootstrap(page, PROJECT);
  await stubMockedStudioSession(page, { projectName: PROJECT });
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  for (const list of ['/api/v1/management/links', '/api/deploy/run-hosts', '/api/auth/runners',
    '/api/v1/management/device-logins', '/api/v1/management/provider-refusals?days=14',
    '/api/v1/management/claim-gate-events?days=14', '/api/v1/management/runner-infrastructure-failures',
    '/api/v1/management/remote-hosts/provider-auth', '/api/runner/project-chat/usage']) {
    await page.route(`**${list}`, route => route.fulfill({ json: [] }));
  }
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, route =>
    route.fulfill({ json: { project: PROJECT, turns } }));
  await page.route('**/api/runner/orchestrator-chat/model-allow-list', route => route.fulfill({ json: ALLOW_LIST }));
  await page.route(/\/api\/cli\/claude\/models(?:\?.*)?$/, route =>
    route.fulfill({ json: { models: CLAUDE_CATALOGUE, source: 'claude-fixture' } }));
  await page.route(/\/api\/cli\/(?:codex|gemini)\/models(?:\?.*)?$/, route =>
    route.fulfill({ json: { models: [], source: 'fixture' } }));
  await page.route(/\/api\/projects\/[^/]+\/chat-metadata$/, route => route.fulfill({ json: { chatMetadataEnabled: true } }));
  await installStreamedTurnBridge(page);
}

async function openSheet(page: Page) {
  const sheet = page.getByTestId('orch-side-sheet');
  if (!(await sheet.isVisible())) await page.getByTestId('orch-side-sheet-toggle').click();
  await expect(sheet).toBeVisible();
}

for (const theme of ['light', 'dark'] as const) {
  test(`offers the allow-list and names both models of a fallback turn in ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await installTranscript(page);
    const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
    mkdirSync(results, { recursive: true });

    await page.goto('/', { waitUntil: 'domcontentloaded' });
    await setTheme(page, theme);
    await openSheet(page);

    const conversation = page.getByTestId('orchestrator-conversation');
    await expect(conversation).toContainText('two blockers remain');
    await expect(page.getByTestId('orch-side-sheet')).toContainText('claude-haiku-5-5 (configured gpt-6.2-sol)');
    await page.getByTestId('orch-side-sheet').screenshot({ path: resolve(results, `chat-model-mismatch-${theme}.png`) });

    const trigger = page.getByTestId('cac-model-selector-trigger');
    await expect(trigger).toHaveAttribute('aria-label', /claude-opus-5-5.*low/);
    await trigger.click();
    for (const cli of ['claude', 'codex', 'gemini']) {
      await expect(page.getByTestId(`cac-model-selector-picker-cli-${cli}`)).toBeEnabled();
    }
    for (const model of ALLOW_LIST.entries[0].models) {
      await expect(page.getByTestId(`cac-model-selector-picker-model-${model}`)).toHaveCount(1);
    }
    // The CLI catalogue lists Claude Opus 4.8, but the allow-list does not.
    await expect(page.getByTestId('cac-model-selector-picker-model-claude-opus-4-8')).toHaveCount(0);
    await page.getByTestId('cac-model-selector-picker').screenshot({ path: resolve(results, `chat-model-allow-list-picker-${theme}.png`) });
  });
}

import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installOrchestratorChatBootstrap } from '../helpers/orchestrator-chat-bootstrap';
import { mockPortraits } from '../helpers/member-portraits';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { toggleProjectChat } from '../helpers/studio-nav';
import { installStreamedTurnBridge } from '../helpers/streamed-chat-turns';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

/**
 * AGT-5166 (owner decision E2 of 19 December 2026): a chat with a team member
 * starts on the member's chat model, the person can switch the model for the
 * open conversation, and the next conversation starts on the member's model
 * again. Every API route is stubbed, the switch store included, so the spec
 * needs no model.
 */

const PROJECT = 'member-model-fixture';
const TASK_KEY = 'AGT-7';
const PROJECT_CONTEXT = `project:${PROJECT}`;
const TASK_CONTEXT = `task:${PROJECT}/${TASK_KEY}`;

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

const CLAUDE_CATALOGUE = ['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-haiku-5-5', 'claude-fable-5-2'].map(id => ({
  id, label: id, available: true, thinkingLevels: ['low', 'medium', 'high'], defaultThinkingLevel: 'low',
}));

/** The member's chat model from its team file, as the recipient preview reports it. */
const QUINN = {
  instanceId: 'quality-lead-member-model', handle: '@quinn', name: 'Quinn', role: 'Quality lead',
  chatModel: { cliType: 'claude', model: 'claude-sonnet-5-5', thinkingLevel: 'medium' },
};

function session(contextKey: string, kind: string, taskKey: string | null) {
  return {
    contextKey, kind, projectId: PROJECT, taskKey, updatedAt: '2026-12-19T10:00:00Z', model: null,
    cumulativeInputTokens: 0, cumulativeOutputTokens: 0, cumulativeCacheReadTokens: 0,
    cumulativeCacheCreationTokens: 0, runtimeStatus: 'idle', queuePosition: 0, turnCount: 2,
  };
}

async function install(page: Page, saved: [string, unknown][]) {
  const switches = new Map<string, unknown>();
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
    route.fulfill({ json: { project: PROJECT, turns: [] } }));
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat\/recipient$/, route =>
    route.fulfill({ json: { recipient: QUINN, reason: 'coverage', candidates: [QUINN], unavailable: [] } }));
  await page.route('**/api/runner/orchestrator-chat/model-allow-list', route => route.fulfill({ json: ALLOW_LIST }));
  await page.route(/\/api\/orchestrator\/sessions\/chat-model(?:\?.*)?$/, route => {
    const request = route.request();
    if (request.method() === 'POST') {
      const { contextKey, ...choice } = request.postDataJSON() as { contextKey: string; model?: string };
      const override = choice.model ? choice : null;
      saved.push([contextKey, override]);
      switches.set(contextKey, override);
      return route.fulfill({ json: { contextKey, override } });
    }
    const contextKey = new URL(request.url()).searchParams.get('contextKey') ?? '';
    return route.fulfill({ json: { contextKey, override: switches.get(contextKey) ?? null } });
  });
  await page.route(/\/api\/v1\/studio\/orchestrator\/sessions$/, route => route.fulfill({
    json: { sessions: [session(PROJECT_CONTEXT, 'project', null), session(TASK_CONTEXT, 'task', TASK_KEY)] },
  }));
  await page.route(/\/api\/cli\/claude\/models(?:\?.*)?$/, route =>
    route.fulfill({ json: { models: CLAUDE_CATALOGUE, source: 'claude-fixture' } }));
  await page.route(/\/api\/cli\/(?:codex|gemini)\/models(?:\?.*)?$/, route =>
    route.fulfill({ json: { models: [], source: 'fixture' } }));
  await page.route(/\/api\/projects\/[^/]+\/chat-metadata$/, route => route.fulfill({ json: { chatMetadataEnabled: true } }));
  await installStreamedTurnBridge(page);
}

async function choose(page: Page, model: string, effort: string) {
  const trigger = page.getByTestId('cac-model-selector-trigger');
  await trigger.click();
  await page.getByTestId(`cac-model-selector-picker-model-${model}`).click();
  await trigger.click();
  await page.getByTestId(`cac-model-selector-picker-thinking-${effort}`).click();
  await expect(trigger).toHaveAttribute('aria-label', new RegExp(`${model}.*${effort}`));
  // Keep the trigger's hover and focus tooltip off the capture.
  await page.mouse.move(1, 1);
  await trigger.blur();
}

for (const theme of ['light', 'dark'] as const) {
  test(`starts on the member model, switches one conversation and starts the next one on the member model in ${theme}`,
    async ({ page }) => {
      await page.setViewportSize({ width: 1440, height: 900 });
      const saved: [string, unknown][] = [];
      await install(page, saved);
      const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
      mkdirSync(results, { recursive: true });

      await page.goto('/', { waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      const sheet = page.getByTestId('orch-side-sheet');
      if (!(await sheet.isVisible())) await toggleProjectChat(page);
      await expect(sheet).toBeVisible();

      const trigger = page.getByTestId('cac-model-selector-trigger');
      const source = page.getByTestId('orch-chat-model-source');
      await expect(sheet.getByTestId('chat-recipient-label')).toHaveText('@quinn');
      await expect(trigger).toHaveAttribute('aria-label', /claude-sonnet-5-5.*medium/);
      await expect(source).toHaveText("claude-sonnet-5-5 · medium · Quinn's chat model");
      await sheet.screenshot({ path: resolve(results, `member-chat-model-default-${theme}.png`) });

      await choose(page, 'claude-haiku-5-5', 'high');
      await expect(source).toContainText('claude-haiku-5-5 · high · switched for this conversation');
      await expect(page.getByTestId('orch-chat-model-reset')).toBeVisible();
      await expect(page.getByTestId('orch-chat-model-reset')).toHaveText("Use Quinn's model");
      expect(saved.at(-1)).toEqual([PROJECT_CONTEXT,
        { cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'high' }]);
      await sheet.screenshot({ path: resolve(results, `member-chat-model-switched-${theme}.png`) });

      await page.getByTestId('orch-open-chats-panel').click();
      await page.getByTestId(`chat-session-row-${TASK_CONTEXT}`).getByTestId('chat-session-open').click();
      await page.mouse.move(1, 1);
      await expect(trigger).toHaveAttribute('aria-label', /claude-sonnet-5-5.*medium/);
      await expect(source).toHaveText("claude-sonnet-5-5 · medium · Quinn's chat model");
      await expect(page.getByTestId('orch-chat-model-reset')).toHaveCount(0);
      await sheet.screenshot({ path: resolve(results, `member-chat-model-next-conversation-${theme}.png`) });
    });

  test(`fits the model line and its reset on a phone in ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    const saved: [string, unknown][] = [];
    await install(page, saved);
    const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
    mkdirSync(results, { recursive: true });

    await page.goto('/', { waitUntil: 'domcontentloaded' });
    await setTheme(page, theme);
    const sheet = page.getByTestId('orch-side-sheet');
    if (!(await sheet.isVisible())) await toggleProjectChat(page);
    await expect(sheet).toBeVisible();
    const source = page.getByTestId('orch-chat-model-source');
    await expect(source).toHaveText("claude-sonnet-5-5 · medium · Quinn's chat model");

    await choose(page, 'claude-haiku-5-5', 'high');
    const reset = page.getByTestId('orch-chat-model-reset');
    await expect(reset).toBeVisible();
    const fits = await source.evaluate(element => element.scrollWidth <= element.clientWidth
      && element.getBoundingClientRect().right <= window.innerWidth);
    expect(fits).toBe(true);
    await page.screenshot({ path: resolve(results, `member-chat-model-switched-phone-${theme}.png`) });

    await reset.click();
    await expect(source).toHaveText("claude-sonnet-5-5 · medium · Quinn's chat model");
    expect(saved.at(-1)).toEqual([PROJECT_CONTEXT, null]);
    await page.screenshot({ path: resolve(results, `member-chat-model-reset-phone-${theme}.png`) });
    expect(errors).toEqual([]);
  });
}

/** AGT-5549: the picture of the team file stands beside the member's answers and in the recipient chip. */
for (const [width, height] of [[1440, 900], [390, 844]] as const) {
  for (const theme of ['light', 'dark'] as const) {
    test(`shows the member's picture, and the monogram without one, at ${width} px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height });
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      await install(page, []);
      const portraits = await mockPortraits(page, 'ws-default');
      const quinn = { ...QUINN, portraitUrl: portraits.first };
      const answer = (id: string, ts: string, name: string, text: string, memberPortraitUrl?: string) => ({
        id, ts, role: 'orchestrator', text, memberInstanceId: `member-${name.toLowerCase()}`,
        memberHandle: `@${name.toLowerCase()}`, memberName: name, memberRole: 'Quality lead', memberPortraitUrl,
      });
      await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, route => route.fulfill({ json: { project: PROJECT, turns: [
        { id: 'u1', ts: '2026-12-19T10:00:00Z', role: 'user', text: 'Can we ship today?' },
        answer('a1', '2026-12-19T10:00:10Z', 'Quinn', 'Not yet. The sign-in has no test, and the proof is missing on the card.', portraits.first),
        { id: 'u2', ts: '2026-12-19T10:01:00Z', role: 'user', text: 'What do you say, Rhea?' },
        answer('a2', '2026-12-19T10:01:10Z', 'Rhea', 'The hosts are ready. I would wait for the test as well.'),
      ] } }));
      await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat\/recipient$/, route =>
        route.fulfill({ json: { recipient: quinn, reason: 'coverage', candidates: [quinn], unavailable: [] } }));

      await page.goto('/', { waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      const sheet = page.getByTestId('orch-side-sheet');
      if (!(await sheet.isVisible())) await page.getByTestId('orch-side-sheet-toggle').click();
      await expect(sheet).toBeVisible();
      const avatars = sheet.locator('.msg__participant-avatar');
      await expect(avatars).toHaveCount(2);
      await expect(avatars.first().locator('img')).toHaveAttribute('src', portraits.first);
      await expect(avatars.nth(1).locator('img')).toHaveCount(0);
      await expect(avatars.nth(1)).toContainText('RH');
      await expect(sheet.locator('.recipient-chip img')).toHaveAttribute('src', portraits.first);
      const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
      mkdirSync(results, { recursive: true });
      await (width === 390 ? page : sheet).screenshot({ path: resolve(results, `member-chat-look-${width}-${theme}.png`) });
      expect(errors).toEqual([]);
    });
  }
}

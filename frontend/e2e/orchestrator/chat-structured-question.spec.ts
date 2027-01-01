import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installOrchestratorChatBootstrap } from '../helpers/orchestrator-chat-bootstrap';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { installStreamedTurnBridge } from '../helpers/streamed-chat-turns';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

/**
 * CH-9 (decision CH-D7 option A): a reply's stored `studio-question` renders
 * as the coding-agent-chat option block; a click is sent as the next user
 * message with the structured answer, and after a reload the transcript
 * shows the decision read-only. Every API route is stubbed (the chat routes
 * with a small stateful transcript), so the spec runs in the mocked suite and
 * on the demo stack without a model.
 */

const PROJECT = 'question-fixture';

interface Turn {
  id: string;
  ts: string;
  role: 'user' | 'orchestrator';
  text: string;
  question?: unknown;
  answer?: unknown;
}

const question = {
  id: 'deploy-target',
  question: 'Where should the release candidate run first?',
  allowOther: true,
  options: [
    { id: 'staging', label: 'Staging', detail: 'Same data shape as production, no customers.', recommended: true },
    { id: 'canary', label: 'Canary', detail: 'Five percent of production traffic.', recommended: false },
    { id: 'production', label: 'Production', recommended: false },
  ],
};

async function installTranscript(page: Page) {
  await installOrchestratorChatBootstrap(page, PROJECT);
  await stubMockedStudioSession(page, { projectName: PROJECT });
  // Shell reads the chat bootstrap's catch-all would answer with an object.
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  for (const list of ['/api/v1/management/links', '/api/deploy/run-hosts', '/api/auth/runners',
    '/api/v1/management/device-logins', '/api/v1/management/provider-refusals?days=14',
    '/api/v1/management/claim-gate-events?days=14', '/api/v1/management/runner-infrastructure-failures',
    '/api/v1/management/remote-hosts/provider-auth', '/api/runner/project-chat/usage']) {
    await page.route(`**${list}`, route => route.fulfill({ json: [] }));
  }
  const turns: Turn[] = [
    { id: 'u-1', ts: '2026-12-21T09:00:00Z', role: 'user', text: 'Ship the release candidate.' },
    { id: 'reply-1', ts: '2026-12-21T09:00:04Z', role: 'orchestrator',
      text: 'The build is green. I need one choice before I prepare the rollout card.', question },
  ];
  const sent: { text: string; answer?: unknown }[] = [];
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, async route => {
    if (route.request().method() === 'POST') {
      const body = route.request().postDataJSON() as { text: string; answer?: unknown };
      sent.push(body);
      turns.push({ id: `u-${turns.length + 1}`, ts: '2026-12-21T09:01:00Z', role: 'user', text: body.text, answer: body.answer });
      const reply: Turn = { id: `reply-${turns.length + 1}`, ts: '2026-12-21T09:01:03Z', role: 'orchestrator',
        text: 'Staging it is. I will prepare the rollout card for staging.' };
      turns.push(reply);
      await route.fulfill({ json: { project: PROJECT, reply } });
      return;
    }
    await route.fulfill({ json: { project: PROJECT, turns } });
  });
  await installStreamedTurnBridge(page);
  return sent;
}

async function openSheet(page: Page) {
  const sheet = page.getByTestId('orch-side-sheet');
  if (!(await sheet.isVisible())) await page.getByTestId('orch-side-sheet-toggle').click();
  await expect(sheet).toBeVisible();
}

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`answers a structured question and keeps the decision after reload at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      const sent = await installTranscript(page);
      const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
      mkdirSync(results, { recursive: true });

      await page.goto('/', { waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      await openSheet(page);

      const block = page.getByTestId('option-question');
      await expect(block).toContainText(question.question);
      const options = block.getByRole('group', { name: question.question }).getByRole('button');
      await expect(options).toHaveCount(3);
      await expect(block.getByRole('button', { name: /^Staging, recommended/ })).toBeVisible();
      await expect(block.getByRole('textbox', { name: `Your own answer to: ${question.question}` })).toBeVisible();
      await block.screenshot({ path: resolve(results, `chat-question-open-${width}-${theme}.png`) });

      await block.getByRole('button', { name: /^Staging/ }).click();
      await expect.poll(() => sent.length).toBe(1);
      expect(sent[0]).toMatchObject({
        text: 'Answer to question `deploy-target`: Staging (option `staging`)',
        answer: { questionId: 'deploy-target', optionId: 'staging' },
      });
      await expect(block.getByTestId('option-question-answer')).toContainText('Staging');
      await expect(page.getByTestId('orchestrator-conversation')).toContainText('Staging it is.');

      await page.reload({ waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      await openSheet(page);
      const reloaded = page.getByTestId('option-question');
      await expect(reloaded.getByTestId('option-question-answer')).toContainText('Chosen:');
      await expect(reloaded.getByTestId('option-question-answer')).toContainText('Staging');
      await expect(reloaded.getByTestId('option-question-option')).toHaveCount(0);
      await expect(page.getByTestId('orchestrator-conversation')).toContainText('Answer to question');
      expect(sent).toHaveLength(1);
      await page.getByTestId('orch-side-sheet').screenshot({ path: resolve(results, `chat-question-answered-${width}-${theme}.png`) });
    });
  }
}

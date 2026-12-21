import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';

// AGT-5099 (TM-5, decisions TM-D1 and TM-D9 option A): the side sheet shows
// who answers before sending, completes team member handles after @, and
// shows the answering member's name and role. Runs against the isolated demo
// stack (`npm run e2e` with the demo profile): a real backend, the seeded
// demo workspace with its Active Quality lead @quinn-demo on Demo App, and no
// mocked route. Only the Codex CLI is a scripted stand-in, as in
// chat-follow-up-queue.spec.ts.
const RESULTS = resolve(process.env['JOB_RESULTS_DIR']
  ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5099'), 'tm5-recipient');

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(240_000);

let codexPath = '';
let originalCodex = '';
let contextSegment: string | null = null;

test.beforeAll(() => {
  if (process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo') return;
  codexPath = join(process.env['PW_E2E_WORKSPACE']!, 'bin', 'codex');
  originalCodex = readFileSync(codexPath, 'utf8');
  writeFileSync(codexPath, fakeCodex(), { mode: 0o700 });
});

test.afterAll(() => {
  if (codexPath && originalCodex) writeFileSync(codexPath, originalCodex, { mode: 0o700 });
});

test.beforeEach(() => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
});

test('@ completes the seeded member, the chip names the recipient, the answer shows the member, and Studio chat can be chosen', async ({ page, request }) => {
  const restorePolicy = await routeOneShotToCodex(request);
  try {
    await recipientJourney(page);
  } finally {
    await restorePolicy();
  }
});

async function recipientJourney(page: Page): Promise<void> {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.setViewportSize({ width: 1440, height: 960 });
  page.on('request', request => {
    const match = /\/api\/runner\/(.+)\/orchestrator-chat\/turns$/.exec(new URL(request.url()).pathname);
    if (match && request.method() === 'POST') contextSegment = match[1];
  });
  await openChat(page);
  const sheet = page.getByTestId('orch-side-sheet');
  const chip = sheet.getByTestId('chat-recipient-chip');
  const input = sheet.getByTestId('chat-input');

  // 1. Before anything is typed, the one covering member is the recipient.
  await expect(chip.getByTestId('chat-recipient-label')).toHaveText('@quinn-demo', { timeout: 30_000 });
  await expect(chip.getByTestId('chat-recipient-reason')).toContainText('covers this project');
  await capture(page, '01-chip-coverage');

  // 2. Typing @ completes the seeded member.
  await input.fill('@qu');
  const option = sheet.getByTestId('chat-mention-option').filter({ hasText: 'Quinn' });
  await expect(option).toBeVisible();
  await expect(option).toContainText('Quality lead');
  await capture(page, '02-mention-list');
  await input.press('Enter');
  await expect(input).toHaveValue('@quinn-demo ');
  await expect(chip.getByTestId('chat-recipient-label')).toHaveText('@quinn-demo');

  // 3. The member answers under its name and role.
  await input.pressSequentially('how is the release quality?');
  await input.press('Enter');
  const answer = sheet.locator('[data-author-id="quality-lead-demo-app"]').last();
  await expect(answer).toContainText('Quinn checked the release.', { timeout: 60_000 });
  await expect(answer.getByTestId('conversation-message-author')).toHaveText('Quinn');
  await expect(answer.getByTestId('conversation-message-role')).toHaveText('Quality lead');
  await expect(chip.getByTestId('chat-recipient-reason')).toContainText('continues this conversation', { timeout: 30_000 });
  await capture(page, '03-member-answer');

  // 4. Choosing Studio chat in the chip sends the next message to the Studio chat.
  await chip.click();
  await sheet.getByTestId('chat-recipient-option-studio-chat').click();
  await expect(chip.getByTestId('chat-recipient-label')).toHaveText('Studio chat');
  await input.fill('What is on the board?');
  await input.press('Enter');
  await expect(sheet.getByTestId('conversation-view')).toContainText('Studio chat answered.', { timeout: 60_000 });
  const transcript = await readTranscript(page);
  const replies = transcript.filter(turn => turn.role === 'orchestrator');
  expect(replies.at(-2)?.memberInstanceId).toBe('quality-lead-demo-app');
  expect(replies.at(-1)?.memberInstanceId).toBeUndefined();
  await capture(page, '04-studio-chat-chosen');

  // 5. Visual evidence only: the seed has no retired member, so the preview
  // answers as the backend does for a retired handle with a successor.
  await page.route('**/orchestrator-chat/recipient', route => route.fulfill({ json: {
    recipient: { instanceId: 'quality-lead-demo-app', handle: '@quinn-demo', name: 'Quinn', role: 'Quality lead' },
    reason: 'retired-successor', candidates: [],
    retired: { instanceId: 'quality-lead-old', handle: '@mara-demo', name: 'Mara', role: 'Quality lead' },
    successor: { instanceId: 'quality-lead-demo-app', handle: '@quinn-demo', name: 'Quinn', role: 'Quality lead' },
  } }));
  await input.fill('@mara-demo is the release ready?');
  await expect(chip.getByTestId('chat-recipient-reason'))
    .toContainText('@mara-demo is retired · @quinn-demo took over', { timeout: 30_000 });
  await capture(page, '05-retired-warning-tone');
  expect(errors).toEqual([]);
}

const ONE_SHOT_POLICY = '/api/model-selection/policy/consumers/one-shot';
const CLIENT = { 'X-Client-Id': 'local-default' };

/** The workspace's one-shot policy pins Claude; point it at the Codex stand-in for this run. */
async function routeOneShotToCodex(request: APIRequestContext): Promise<() => Promise<void>> {
  const policy = await (await request.get('/api/model-selection/policy')).json() as
    { consumers: Record<string, unknown> };
  const original = policy.consumers['one-shot'];
  expect(original, 'one-shot consumer policy').toBeTruthy();
  const routed = await request.put(ONE_SHOT_POLICY, {
    headers: CLIENT,
    data: { ...(original as object), primary: { cli: 'codex', model: 'gpt-6.2-sol', thinking: 'medium' } },
  });
  expect(routed.ok(), await routed.text()).toBe(true);
  return async () => {
    const restored = await request.put(ONE_SHOT_POLICY, { headers: CLIENT, data: original });
    expect(restored.ok(), await restored.text()).toBe(true);
  };
}

async function openChat(page: Page): Promise<void> {
  await page.addInitScript(() => {
    if (!localStorage.getItem('atp.studio.theme')) localStorage.setItem('atp.studio.theme', 'light');
  });
  await page.goto('/');
  const dismiss = page.getByTestId('crash-recovery-dismiss').first();
  if (await dismiss.isVisible().catch(() => false)) await dismiss.click({ force: true });
  const sheet = page.getByTestId('orch-side-sheet');
  if (!await sheet.isVisible().catch(() => false)) await page.getByTestId('orch-side-sheet-toggle').click();
  await expect(sheet.getByTestId('chat-input')).toBeVisible({ timeout: 30_000 });
}

interface StoredTurn { role: string; text: string; memberInstanceId?: string }

async function readTranscript(page: Page): Promise<StoredTurn[]> {
  expect(contextSegment, 'context of the sent turns').toBeTruthy();
  const response = await page.request.get(`/api/runner/${contextSegment}/orchestrator-chat`, { headers: CLIENT });
  expect(response.ok()).toBe(true);
  return (await response.json() as { turns: StoredTurn[] }).turns;
}

async function capture(page: Page, name: string): Promise<void> {
  await page.mouse.move(0, 0);
  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await page.waitForTimeout(150);
    await page.getByTestId('orch-side-sheet').screenshot({ path: join(RESULTS, `${name}-${theme}.png`) });
  }
  await setTheme(page, 'light');
}

/**
 * Codex stand-in: `exec` reads the prompt from stdin and answers in the JSON
 * line protocol. A member turn's prompt carries the member instructions
 * ("Answer as yourself in the first person"), so the answer says who ran.
 */
function fakeCodex(): string {
  return `#!/usr/bin/env bash
set -uo pipefail
if [[ "\${1:-}" == --version ]]; then echo 'codex 0.0.0'; exit 0; fi
if [[ "\${1:-}" != exec ]]; then echo 'The isolated Playwright stack cannot run codex.' >&2; exit 69; fi
prompt="$(cat)"
echo '{"type":"thread.started","thread_id":"t-recipient-e2e"}'
if grep -q 'Answer as yourself in the first person' <<<"$prompt"; then
  echo '{"type":"item.completed","item":{"id":"m1","type":"agent_message","text":"Quinn checked the release. Two flaky tests remain open."}}'
else
  echo '{"type":"item.completed","item":{"id":"m1","type":"agent_message","text":"Studio chat answered. The board has three cards in review."}}'
fi
echo '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":5}}'
`;
}

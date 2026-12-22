import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';

// AGT-5007 (CH-6, decision CH-D6 option A): a message typed while a chat turn
// runs is queued server-side and sent as the next turn; Send now stops the
// running turn and continues with the new message. Runs against the isolated
// demo stack (`npm run e2e` with the demo profile): a real backend, the seeded
// demo workspace, and no mocked route. Only the Codex CLI is the scripted
// stand-in below, the same shape the backend tests use. The workspace's
// one-shot policy pins Claude, which would route the chat's Codex call to the
// Claude stand-in; the spec points it at Codex for its run and restores it.
const RESULTS = resolve(process.env['JOB_RESULTS_DIR']
  ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5007'), 'ch6-follow-ups');

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(240_000);

let codexPath = '';
let contextSegment: string | null = null;
let originalCodex = '';
let control = '';

test.beforeAll(() => {
  if (process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo') return;
  const workspace = process.env['PW_E2E_WORKSPACE']!;
  codexPath = join(workspace, 'bin', 'codex');
  control = join(workspace, 'chat-follow-up-e2e');
  mkdirSync(control, { recursive: true });
  originalCodex = readFileSync(codexPath, 'utf8');
  writeFileSync(codexPath, fakeCodex(control), { mode: 0o700 });
});

test.afterAll(() => {
  if (codexPath && originalCodex) writeFileSync(codexPath, originalCodex, { mode: 0o700 });
});

test.beforeEach(() => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
});

test('a message typed during a turn is queued, survives a reload and goes out as the next turn; Send now stops and continues', async ({ page, request }) => {
  const restorePolicy = await routeOneShotToCodex(request);
  try {
    await queueAndSendNow(page);
  } finally {
    await restorePolicy();
  }
});

// The demo profile cannot admit a real sender-owned Codex session. Exercise
// the side sheet against the session wire contract; the backend integration
// tests exercise the real app-server RPC with the scripted provider.
test('Send now shows an accepted steering message while its turn remains running', async ({ page }) => {
  const turnId = 'session-steering-turn';
  const at = new Date().toISOString();
  let contextKey = '';
  let queued: { id: string; queuedAt: string; request: { text: string } }[] = [];
  let steered = false;
  await page.route('**/orchestrator-chat/turns', async route => {
    const segment = new URL(route.request().url()).pathname.split('/runner/')[1].split('/orchestrator-chat')[0];
    contextKey = decodeURIComponent(segment);
    await route.fulfill({ status: 202, json: { contextKey, turnId, status: 'running' } });
  });
  await page.route('**/orchestrator-chat/turns/*/events*', route => {
    const base = { contextKey, turnId, at };
    const events = [
      { ...base, seq: 1, type: 'text.delta', label: 'Answer', text: 'Checking the release notes.' },
      ...(steered ? [{ ...base, seq: 2, type: 'steering.message', label: 'Steering',
        stepId: 'steer-1', text: 'Check the migration first.' }] : []),
    ];
    return route.fulfill({ json: { contextKey, turnId, status: 'running', lastSeq: events.length,
      droppedEvents: 0, events } });
  });
  await page.route('**/orchestrator-chat/follow-ups', async route => {
    if (route.request().method() === 'POST') {
      const item = { id: 'steer-1', queuedAt: at, request: route.request().postDataJSON() };
      queued = [item];
      await route.fulfill({ json: { contextKey, item, startedTurnId: null } });
    } else {
      await route.fulfill({ json: { contextKey, items: queued, runningTurnId: contextKey ? turnId : null } });
    }
  });
  await page.route('**/orchestrator-chat/follow-ups/*/send-now', async route => {
    steered = true;
    queued = [];
    await route.fulfill({ status: 202, json: { contextKey, turnId, status: 'running', stoppedTurnId: null, steered: true } });
  });
  await page.setViewportSize({ width: 1440, height: 960 });
  await openChat(page);
  const sheet = page.getByTestId('orch-side-sheet');
  const conversation = sheet.getByTestId('conversation-view');
  await send(page, 'Review the release notes.');
  await expect(conversation).toContainText('Checking the release notes.');
  await send(page, 'Check the migration first.');
  await sheet.getByTestId('chat-queue-send-now').click();
  await expect(conversation.getByTestId('conversation-message-item').filter({ hasText: 'Check the migration first.' }))
    .toContainText('Steering');
  await expect(conversation).toHaveAttribute('data-running', 'true');
  await expect(sheet.getByTestId('chat-queue')).toHaveCount(0);
  await capture(page, '04-session-steering');
});

async function queueAndSendNow(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 960 });
  page.on('request', request => {
    const match = /\/api\/runner\/(.+)\/orchestrator-chat\/turns$/.exec(new URL(request.url()).pathname);
    if (match && request.method() === 'POST') contextSegment = match[1];
  });
  await openChat(page);
  const sheet = page.getByTestId('orch-side-sheet');
  const conversation = sheet.getByTestId('conversation-view');
  const composerQueue = sheet.getByTestId('chat-queue');

  // 1. A held turn runs: the composer still accepts text and queues it.
  hold();
  await send(page, 'Summarise the open export work.');
  await expect(conversation).toContainText('Partial answer before the stop (1).', { timeout: 60_000 });
  await send(page, 'Also list the open risks.');
  await send(page, 'Drop this one.');
  await send(page, 'And name the owner.');
  await expect(composerQueue.getByTestId('chat-queue-item')).toHaveCount(3);
  await expect(sheet.getByTestId('conversation-queued-item')).toHaveCount(3);

  // Remove one before it is sent.
  await composerQueue.getByTestId('chat-queue-item').filter({ hasText: 'Drop this one.' })
    .getByTestId('chat-queue-remove').click();
  await expect(composerQueue.getByTestId('chat-queue-item')).toHaveCount(2);

  // 2. The queue is stored server-side: a reload shows it again and follows the running turn.
  await page.reload();
  await openChat(page);
  await expect(composerQueue.getByTestId('chat-queue-text'))
    .toHaveText(['Also list the open risks.', 'And name the owner.'], { timeout: 30_000 });
  await expect(sheet.getByTestId('conversation-queued-item')).toHaveCount(2);
  await capture(page, '01-queued-during-turn');

  // 3. The turn ends: both queued messages go out as one next turn.
  release();
  await expect(conversation).toContainText('Answer to the queued follow-ups.', { timeout: 60_000 });
  await expect(composerQueue).toHaveCount(0);
  await expect(sheet.getByTestId('conversation-queued-item')).toHaveCount(0);
  const transcript = await readTranscript(page);
  const combined = transcript.find(turn => turn.role === 'user' && turn.text.startsWith('Also list the open risks.'));
  expect(combined?.text).toBe('Also list the open risks.\n\nAnd name the owner.');
  await capture(page, '02-queue-sent-as-next-turn');

  // 4. Send now: stop the running turn and continue with the new message.
  hold();
  await send(page, 'Draft the release note.');
  await expect(conversation).toContainText('Partial answer before the stop (2).', { timeout: 60_000 });
  await send(page, 'Stop and check the migration first.');
  const queued = composerQueue.getByTestId('chat-queue-item');
  await expect(queued).toHaveCount(1);
  await queued.getByTestId('chat-queue-send-now').click();
  await expect(conversation).toContainText('Answer to the Send now message.', { timeout: 60_000 });
  await expect(conversation).toContainText('Stopped');
  await expect(composerQueue).toHaveCount(0);

  const after = await readTranscript(page);
  const sendNow = after.find(turn => turn.role === 'user' && turn.text.startsWith('I stopped your previous answer'));
  expect(sendNow?.text).toContain('Your answer before the stop:\nPartial answer before the stop (2).');
  expect(sendNow?.text).toContain('Steps you finished before the stop:\n- ');
  expect(sendNow?.text).toContain('New message:\nStop and check the migration first.');
  // Both turns are in the transcript: the stopped one with its partial answer, then the Send now turn.
  const stoppedQuestion = after.findIndex(turn => turn.role === 'user' && turn.text === 'Draft the release note.');
  expect(stoppedQuestion).toBeGreaterThanOrEqual(0);
  expect(after[stoppedQuestion + 1]?.text).toContain('Partial answer before the stop (2).');
  expect(after.indexOf(sendNow!)).toBeGreaterThan(stoppedQuestion);
  await capture(page, '03-send-now-continued');
}

const ONE_SHOT_POLICY = '/api/model-selection/policy/consumers/one-shot';
const CLIENT = { 'X-Client-Id': 'local-default' };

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
  if (page.url() === 'about:blank') await page.goto('/');
  const dismiss = page.getByTestId('crash-recovery-dismiss').first();
  if (await dismiss.isVisible().catch(() => false)) await dismiss.click({ force: true });
  const sheet = page.getByTestId('orch-side-sheet');
  if (!await sheet.isVisible().catch(() => false)) {
    await page.getByTestId('orch-side-sheet-toggle').click();
  }
  await expect(sheet.getByTestId('chat-input')).toBeVisible({ timeout: 30_000 });
}

async function send(page: Page, text: string): Promise<void> {
  const input = page.getByTestId('orch-side-sheet').getByTestId('chat-input');
  await input.fill(text);
  await input.press('Enter');
  await expect(input).toHaveValue('');
}

interface StoredTurn { role: string; text: string }

/** The stored transcript of the context the sheet sends to, read through the app's own route. */
async function readTranscript(page: Page): Promise<StoredTurn[]> {
  expect(contextSegment, 'context of the sent turns').toBeTruthy();
  const response = await page.request.get(`/api/runner/${contextSegment}/orchestrator-chat`,
    { headers: CLIENT });
  expect(response.ok()).toBe(true);
  const body = await response.json() as { turns: StoredTurn[] };
  return body.turns;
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

/** The next Codex turn reports a step and a partial answer, then waits for release(). */
function hold(): void {
  writeFileSync(join(control, 'hold'), '');
}

function release(): void {
  writeFileSync(join(control, 'release'), '');
}

/**
 * Codex stand-in: `exec` reads the prompt from stdin and answers in the JSON
 * line protocol. A turn that finds the hold file takes it, reports one
 * finished command and a partial answer, and waits for the release file (or
 * the stop that kills its process tree). Every other turn answers at once;
 * the answer names whether the prompt was a Send now continuation. Anything
 * else behaves like the isolated stack's provider stub.
 */
function fakeCodex(dir: string): string {
  if (!existsSync(dir)) mkdirSync(dir, { recursive: true });
  return `#!/usr/bin/env bash
set -uo pipefail
if [[ "\${1:-}" == --version ]]; then echo 'codex 0.0.0'; exit 0; fi
if [[ "\${1:-}" != exec ]]; then echo 'The isolated Playwright stack cannot run codex.' >&2; exit 69; fi
prompt="$(cat)"
echo '{"type":"thread.started","thread_id":"t-follow-up-e2e"}'
if mv '${dir}/hold' "${dir}/held-$$" 2>/dev/null; then
  n=$(ls '${dir}' | grep -c '^held-')
  echo '{"type":"item.started","item":{"id":"c1","type":"command_execution","command":"bash -lc '"'"'git status'"'"'","status":"in_progress"}}'
  echo '{"type":"item.completed","item":{"id":"c1","type":"command_execution","command":"bash -lc '"'"'git status'"'"'","exit_code":0,"status":"completed"}}'
  echo '{"type":"item.completed","item":{"id":"m0","type":"agent_message","text":"Partial answer before the stop ('"$n"')."}}'
  while [ ! -f '${dir}/release' ]; do sleep 0.1; done
  rm -f '${dir}/release'
  echo '{"type":"item.completed","item":{"id":"m1","type":"agent_message","text":"Full answer after the hold."}}'
elif grep -q 'I stopped your previous answer' <<<"$prompt"; then
  echo '{"type":"item.completed","item":{"id":"m1","type":"agent_message","text":"Answer to the Send now message."}}'
else
  echo '{"type":"item.completed","item":{"id":"m1","type":"agent_message","text":"Answer to the queued follow-ups."}}'
fi
echo '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":5}}'
`;
}

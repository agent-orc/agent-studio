import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';

// AGT-5103: one question to a member and its second-opinion giver, both blind, with the named dispute
// decider. Runs on the isolated demo stack with a real backend, the three members of
// `seed-demo-workspace.mjs --opinion-team`, a committed team file, the coordinator's decision record
// and no mocked route. Only the Codex CLI is a scripted stand-in. The stack has no signed-in Owner,
// so chat-second-opinion.spec.ts and the backend tests cover the override.
const RESULTS = resolve(process.env['JOB_RESULTS_DIR']
  ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5103'), 'second-opinion-live');
const CLIENT = { 'X-Client-Id': 'local-default' };
const CHAT = '/api/runner/project:Demo%20Platform/orchestrator-chat';
const ONE_SHOT_POLICY = '/api/model-selection/policy/consumers/one-shot';
const QUESTION = 'Shall we ship the importer this week, @avery-platform?';
const member = (key: string): Member => ({ instanceId: `quality-lead-${key}-platform`, handle: `@${key}-platform` });

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(240_000);

let codexPath = '';
let originalCodex = '';

test.beforeAll(() => {
  if (process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo') return;
  codexPath = join(process.env['PW_E2E_WORKSPACE']!, 'bin', 'codex');
  originalCodex = readFileSync(codexPath, 'utf8');
});

test.afterAll(() => {
  if (codexPath && originalCodex) writeFileSync(codexPath, originalCodex, { mode: 0o700 });
});

test.beforeEach(() => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
});

interface Member { instanceId: string; handle: string }
interface Group { decisionId: string; state: string; outcome: string; choice: string | null; canOverride: boolean }

test('asks two members blind, lets the decider settle the split and keeps one decision record', async ({ page, request }) => {
  const policy = await ok<{ consumers: Record<string, object> }>(request.get('/api/model-selection/policy'));
  await ok(request.put(ONE_SHOT_POLICY, {
    headers: CLIENT,
    data: { ...policy.consumers['one-shot'], primary: { cli: 'codex', model: 'gpt-6.2-sol', thinking: 'medium' } },
  }));
  try {
    const [first, giver, decider] = [member('avery'), member('blake'), member('casey')];
    writeFileSync(codexPath, fakeCodex([
      [first, 'FIRST-ANSWER: every sample file imported.', 'yes', 'Ship it this week.'],
      [giver, 'Large files show no progress, so people start the import twice.', 'no', 'Wait for the progress bar.'],
      [decider, 'Double imports cost more than a week. I support Blake.', 'no', 'Ship after the progress bar.'],
    ]), { mode: 0o700 });
    await journey(page, request, first, giver, decider);
  } finally {
    await ok(request.put(ONE_SHOT_POLICY, { headers: CLIENT, data: policy.consumers['one-shot'] }));
  }
});

async function journey(page: Page, request: APIRequestContext, first: Member, giver: Member, decider: Member): Promise<void> {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.setViewportSize({ width: 1440, height: 1100 });
  await page.goto('/#/projects/demo-platform/board');
  const dismiss = page.getByTestId('crash-recovery-dismiss').first();
  if (await dismiss.isVisible().catch(() => false)) await dismiss.click({ force: true });
  const sheet = page.getByTestId('orch-side-sheet');
  const input = sheet.getByTestId('chat-input');
  // The sheet can still be opening on a busy host, and a click then closes it: retry until it stays open.
  await expect(async () => {
    if (!await input.isVisible()) await page.getByTestId('orch-side-sheet-toggle').click({ timeout: 2_000 });
    await expect(input).toBeVisible({ timeout: 5_000 });
  }).toPass({ timeout: 60_000 });

  // 1. Without a giver in the team file, the chat says so, links the team editor and starts no turn.
  await input.fill(QUESTION);
  await expect(sheet.getByTestId('chat-recipient-label')).toHaveText(first.handle, { timeout: 30_000 });
  await sheet.getByTestId('orch-chat-ask-with-opinion').click();
  const conversation = sheet.getByTestId('orchestrator-conversation');
  await expect(conversation).toContainText('names no second-opinion giver for @avery-platform', { timeout: 30_000 });
  await expect(conversation.getByRole('link', { name: 'Open team editor' }))
    .toHaveAttribute('href', '#/workspace/team/editor%3APROJ-002?workspace=ws-default');
  await expect(input).toHaveValue(QUESTION);
  await capture(page, '01-missing-giver');

  // 2. With the relations committed, both turns start after the count and cost are confirmed.
  commitTeam(first, giver, decider);
  await sheet.getByTestId('orch-chat-ask-with-opinion').click();
  await expect(sheet.getByTestId('orch-chat-opinion-estimate')).toContainText('Starts 2 member turns, or 3 if the verdicts differ.');
  await capture(page, '02-confirm');
  await sheet.getByTestId('orch-chat-opinion-start').click();

  // 3. One group holds both answers, the outcome and the decider's verdict.
  const group = conversation.getByTestId('opinion-group');
  await expect(group.getByTestId('opinion-group-outcome')).toContainText('Dissent', { timeout: 60_000 });
  await expect(group.getByTestId('opinion-decision')).toContainText('I support Blake', { timeout: 60_000 });
  await expect(group).toHaveCount(1);
  await expect(group.getByTestId('opinion-blind')).toHaveCount(1);
  await expect(sheet.getByTestId('orch-chat-opinions')).toContainText('The verdicts differ · 3 member turns', { timeout: 30_000 });
  await capture(page, '03-dissent');

  // The scripted CLI kept every member prompt: the giver's has the question and nothing of the first answer.
  const prompts = readFileSync(join(process.env['PW_E2E_WORKSPACE']!, 'opinion-prompts.log'), 'utf8').split('=== PROMPT END ===\n');
  const giverPrompts = prompts.filter(prompt => prompt.includes(`Handle: ${giver.handle}`));
  expect(giverPrompts).toHaveLength(1);
  expect(giverPrompts[0]).toContain(QUESTION);
  expect(giverPrompts[0]).not.toContain('FIRST-ANSWER');
  expect(prompts.filter(prompt => prompt.includes(`Handle: ${decider.handle}`))).toHaveLength(1);

  // 4. The coordinator's record holds the exchange; the chat wrote none of its own.
  const { opinionGroups } = await ok<{ opinionGroups: Group[] }>(request.get(CHAT, { headers: CLIENT }));
  expect(opinionGroups).toHaveLength(1);
  expect(opinionGroups[0]).toMatchObject({ state: 'done', outcome: 'dissent', choice: 'no', canOverride: false });
  await expect(sheet.getByTestId('orch-chat-opinion-override')).toHaveCount(0);
  const record = await ok<object>(request.get(`/api/decision-records/${opinionGroups[0].decisionId}`, { headers: CLIENT }));
  const stored = JSON.stringify(record);
  for (const text of ['Ship it this week.', 'Wait for the progress bar.', 'Ship after the progress bar.']) expect(stored).toContain(text);
  writeFileSync(join(RESULTS, 'decision-record.json'), JSON.stringify(record, null, 2));
  await page.goto(`/#/decisions/${opinionGroups[0].decisionId}`);
  await expect(page.getByText('Ship after the progress bar.').first()).toBeVisible({ timeout: 30_000 });
  await page.screenshot({ path: join(RESULTS, '04-decision-record.png') });
  expect(errors).toEqual([]);
}

/** Commit the project's team file the way a person edits it by hand. */
function commitTeam(first: Member, giver: Member, decider: Member): void {
  const workspace = process.env['PW_E2E_WORKSPACE']!;
  const checkout = join(workspace, 'team-checkout');
  const git = (cwd: string, ...args: string[]) => execFileSync('git', ['-C', cwd, ...args], { stdio: 'pipe' });
  git(workspace, 'clone', '-q', '--', join(workspace, '.security', 'studio-data'), checkout);
  const folder = join(checkout, 'workspaces', 'ws-default', 'projects', 'PROJ-002');
  mkdirSync(folder, { recursive: true });
  writeFileSync(join(folder, 'team.json'), JSON.stringify({
    schemaVersion: 1, members: [first, giver, decider].map(item => item.instanceId), rights: [],
    relations: [
      { kind: 'second-opinion-for', from: giver.instanceId, to: first.instanceId },
      { kind: 'decides-disputes-of', from: decider.instanceId, to: first.instanceId },
    ],
  }, null, 2));
  git(checkout, 'add', '--', '.');
  git(checkout, '-c', 'user.name=Demo Owner', '-c', 'user.email=demo-owner@example.invalid', 'commit', '-qm', 'Name a second-opinion giver');
  git(checkout, 'push', '-q', 'origin', 'HEAD:main');
}

async function ok<T>(pending: ReturnType<APIRequestContext['get']>): Promise<T> {
  const response = await pending;
  expect(response.ok(), `${response.url()}: ${response.status()} ${await response.text()}`).toBe(true);
  return await response.json() as T;
}

async function capture(page: Page, name: string): Promise<void> {
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
  await page.mouse.move(0, 0);
  for (const theme of ['light', 'dark'] as Theme[]) {
    await setTheme(page, theme);
    await page.waitForTimeout(150);
    await page.getByTestId('orch-side-sheet').screenshot({ path: join(RESULTS, `${name}-${theme}.png`) });
  }
  await setTheme(page, 'light');
}

/** Codex stand-in: keeps each prompt and answers as the member the prompt addresses, with its verdict block. */
function fakeCodex(replies: [Member, string, string, string][]): string {
  const cases = replies.map(([member, text, stance, position]) => {
    const answer = `${text}\n\n\`\`\`studio-verdict\n${JSON.stringify({ position, stance })}\n\`\`\``;
    const item = JSON.stringify({ type: 'item.completed', item: { id: 'm1', type: 'agent_message', text: answer } });
    return `if grep -q '^Handle: ${member.handle}' <<<"$prompt"; then\n  cat <<'REPLY'\n${item}\nREPLY\nfi`;
  }).join('\n');
  return `#!/usr/bin/env bash
set -uo pipefail
if [[ "\${1:-}" == --version ]]; then echo 'codex 0.0.0'; exit 0; fi
if [[ "\${1:-}" != exec ]]; then echo 'The isolated Playwright stack cannot run codex.' >&2; exit 69; fi
prompt="$(cat)"
printf '%s\\n=== PROMPT END ===\\n' "$prompt" >> "\${PW_E2E_WORKSPACE}/opinion-prompts.log"
echo '{"type":"thread.started","thread_id":"t-opinion-e2e"}'
${cases}
echo '{"type":"turn.completed","usage":{"input_tokens":900,"cached_input_tokens":0,"output_tokens":120}}'
`;
}

import { chromium } from '../../frontend/node_modules/playwright/index.mjs';
import { join } from 'node:path';
import { createRun, scripts, clockTurn, sleep, unsupported } from './common.mjs';
import { checkAnswer } from './checks.mjs';

const baseURL = process.env.CHAT_BENCH_BASE_URL;
const project = process.env.CHAT_BENCH_PROJECT;
if (!baseURL || !project) throw new Error('Set CHAT_BENCH_BASE_URL and CHAT_BENCH_PROJECT');
const { dir, run, save } = createRun(process.env.CHAT_BENCH_VARIANT ?? 'studio', { project, baseURL, timingSource: 'browser DOM and turn event replay (100 ms polling)' });
const browser = await chromium.launch();
const context = await browser.newContext({ baseURL, viewport: { width: 1440, height: 900 }, storageState: process.env.CHAT_BENCH_STORAGE_STATE || undefined });
const page = await context.newPage();
page.setDefaultTimeout(30_000);
const composer = page.locator('cac-chat textarea');
const send = page.getByTestId('chat-send');
const stop = page.locator('cac-chat').getByRole('button', { name: 'Stop reply', exact: true });
const conversation = page.getByTestId('orchestrator-conversation');
const timeout = Number(process.env.CHAT_BENCH_TURN_TIMEOUT || 300) * 1000;
const isChatPost = response => response.request().method() === 'POST' && /\/orchestrator-chat\/turns$/.test(new URL(response.url()).pathname);

async function json(url) {
  const response = await context.request.get(url);
  if (!response.ok()) throw new Error(`GET ${new URL(url).pathname}: ${response.status()}`);
  return response.json();
}
async function dismissDialog() {
  if (await page.getByTestId('error-dialog-overlay').isVisible()) await page.keyboard.press('Escape');
}
async function openChat() {
  await page.goto('/');
  const workspace = page.getByTestId('studio-workspace-picker-trigger');
  await workspace.waitFor();
  await workspace.click();
  await page.getByRole('menu', { name: 'Workspace picker' }).getByRole('menuitem', { name: process.env.CHAT_BENCH_WORKSPACE ?? 'All workspaces', exact: true }).click();
  const picker = page.getByTestId('studio-project-picker-trigger');
  await picker.waitFor();
  await dismissDialog();
  await picker.click();
  await page.getByTestId('studio-project-picker-panel').getByText(project, { exact: true }).click();
  await dismissDialog();
  const sheet = page.getByTestId('orch-side-sheet');
  if (!(await sheet.isVisible())) await page.getByTestId('orch-side-sheet-toggle').click();
  await dismissDialog();
  await composer.waitFor();
}
async function visibleOutput() {
  return conversation.locator('[data-testid="conversation-message-message.orchestrator"] [data-payload-type], [data-testid="conversation-tool-burst"], [data-testid="conversation-tool-burst-group"]').allTextContents();
}
async function startTurn(message, scenario) {
  await composer.fill(message);
  await send.click({ trial: true });
  const before = await visibleOutput();
  const pending = page.waitForResponse(isChatPost, { timeout });
  const timer = clockTurn(message);
  scenario.turns.push(timer.turn);
  await send.click();
  const accepted = await pending;
  if (!accepted.ok()) throw new Error(`Turn rejected: HTTP ${accepted.status()} ${await accepted.text()}`);
  const body = await accepted.json();
  timer.turn.turnId = body.turnId;
  const url = accepted.url();
  const eventsUrl = `${url}/${encodeURIComponent(body.turnId)}/events`;
  return { ...timer, before, url, eventsUrl };
}
async function observe(active, scenario, script) {
  const { turn, elapsed, eventsUrl, url, before } = active;
  let seq = 0, replyId, text = '', stopAt = null, followUpDue = false;
  const limit = timeout / 1000;
  while (elapsed() < limit) {
    const result = await json(`${eventsUrl}?after=${seq}`);
    for (const event of result.events) {
      seq = event.seq;
      if (/^(step|text)\./.test(event.type)) turn.firstEventSeconds ??= elapsed();
      if (event.type === 'text.delta' || event.type === 'text.completed') {
        if (event.text?.trim()) turn.firstTextSeconds ??= elapsed();
        if (event.type === 'text.completed') text += event.text ?? '';
      }
      replyId = event.replyTurnId ?? replyId;
      if (event.error) turn.error = event.error;
    }
    const now = await visibleOutput();
    if (turn.firstEventSeconds !== null && JSON.stringify(now) !== JSON.stringify(before)) turn.firstOutputSeconds ??= elapsed();
    if (script.followUp && elapsed() >= script.followUp.delaySeconds && !followUpDue) {
      followUpDue = true;
      scenario.followUp = { requestedAtSeconds: elapsed(), delivery: 'after the end',
        reason: result.status === 'running' ? 'Composer is disabled during the current turn' : 'Initial turn already ended' };
      // Current composer does not expose a steer/queue action. Send after completion.
    }
    if (script.stopAfterSeconds && elapsed() >= script.stopAfterSeconds && stopAt === null && result.status === 'running') {
      if (await stop.isVisible()) {
        stopAt = elapsed();
        turn.stopRequestedSeconds = stopAt;
        await stop.click();
      } else {
        turn.stopSupport = unsupported('Composer has no Stop control');
      }
    }
    if (result.status !== 'running') {
      turn.status = result.status;
      if (result.status === 'failed' && turn.firstEventSeconds === null) turn.firstOutputSeconds = null;
      turn.endSeconds = elapsed();
      if (stopAt !== null && result.status === 'stopped') {
        const terminalSeq = seq;
        await sleep(1000);
        const quiet = await json(`${eventsUrl}?after=${terminalSeq}`);
        turn.quiet = quiet.status === 'stopped' && quiet.events.length === 0;
        if (turn.quiet) turn.stopSeconds = turn.endSeconds - stopAt;
      }
      if (replyId) {
        const history = await json(url.replace(/\/turns$/, ''));
        const reply = history.turns.find(item => item.id === replyId);
        if (reply) {
          text = reply.text ?? text;
          turn.metadata = reply.metadata ?? {};
          turn.configuredModel = reply.configuredModel;
          turn.cliType = reply.cliType;
          turn.error ??= reply.errorMessage;
        }
      }
      turn.answer = text;
      turn.artifactSupport = unsupported('Current Orchestrator chat exposes no versioned HTML artifact surface');
      if (script.stopAfterSeconds && stopAt === null && !turn.stopSupport) turn.stopSupport = { status: 'not measured', reason: 'Turn ended before Stop deadline' };
      await page.screenshot({ path: join(dir, `${scenario.id}-${scenario.turns.length}.png`) });
      return text;
    }
    await sleep(100);
  }
  throw new Error('Turn timed out');
}

await context.tracing.start({ screenshots: true, snapshots: true });
await context.tracing.startChunk({ title: 'Setup' });
let traceName = 'setup';
try {
  await openChat();
  await context.tracing.stopChunk({ path: join(dir, 'trace-setup.zip') });
  traceName = null;
  for (const script of scripts) {
    const scenario = { id: script.id, turns: [] };
    run.scenarios.push(scenario);
    if (script.action === 'clickComment') {
      Object.assign(scenario, unsupported('Current Orchestrator chat has no artifact click-comment UI'));
      save();
      continue;
    }
    let text;
    await context.tracing.startChunk({ title: script.id });
    traceName = script.id;
    try {
      const active = await startTurn(script.message, scenario);
      text = await observe(active, scenario, script);
      if (script.followUp) {
        const remaining = script.followUp.delaySeconds - active.elapsed();
        if (remaining > 0) await sleep(remaining * 1000);
        scenario.followUp ??= { requestedAtSeconds: active.elapsed(), delivery: 'after the end', reason: 'Initial turn ended before follow-up deadline' };
        const follow = await startTurn(script.followUp.message, scenario);
        scenario.followUp.sentAtSeconds = (Date.parse(follow.turn.sentAt) - Date.parse(active.turn.sentAt)) / 1000;
        text = await observe(follow, scenario, {});
        scenario.totalSeconds = (Date.parse(follow.turn.sentAt) - Date.parse(active.turn.sentAt)) / 1000 + follow.turn.endSeconds;
      }
      scenario.checks = script.stopAfterSeconds
        ? { stopped: scenario.turns[0].status === 'stopped', quiet: scenario.turns[0].quiet ?? false }
        : await checkAnswer(browser, script, text);
      scenario.status = scenario.turns.some(t => t.status === 'failed') ? 'failed' : Object.values(scenario.checks).every(Boolean) ? 'passed' : 'failed';
      if (script.stopAfterSeconds && scenario.turns[0].stopSupport?.status === 'not supported') scenario.status = 'not supported';
    } catch (error) {
      scenario.status = 'error';
      scenario.error = String(error);
      if (scenario.turns.at(-1)?.status === 'running') scenario.turns.at(-1).status = 'error';
      await page.screenshot({ path: join(dir, `${script.id}-error.png`) }).catch(() => {});
    }
    await context.tracing.stopChunk({ path: join(dir, 'trace-' + script.id + '.zip') });
    traceName = null;
    console.log(script.id, scenario.status);
    save();
    if (scenario.status === 'error') { process.exitCode = 1; break; }
  }
} catch (error) {
  run.error = String(error);
  process.exitCode = 1;
  await page.screenshot({ path: join(dir, 'setup-error.png') }).catch(() => {});
} finally {
  run.finishedAt = new Date().toISOString();
  save();
  if (traceName) await context.tracing.stopChunk({ path: join(dir, 'trace-' + traceName + '.zip') });
  await context.tracing.stop();
  await browser.close();
  console.log(dir);
}

import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { mkdtempSync, cpSync, rmSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { chromium } from '../../frontend/node_modules/playwright/index.mjs';
import { root, createRun, scripts, clockTurn, sleep, unsupported, treeChecksum } from './common.mjs';
import { checkAnswer, checkProjectAnswer } from './checks.mjs';

const { run, dir, save } = createRun(process.env.CHAT_BENCH_VARIANT ?? 'claude-code', {
  model: process.env.CHAT_BENCH_MODEL ?? 'CLI default', timingSource: 'stream-json arrival and local HTML file polling (100 ms)'
});
const browser = await chromium.launch();
const timeout = Number(process.env.CHAT_BENCH_TURN_TIMEOUT || 300) * 1000;

function htmlFiles(cwd) {
  return readdirSync(cwd, { recursive: true, withFileTypes: true })
    .filter(entry => entry.isFile() && /\.html?$/i.test(entry.name))
    .map(entry => {
      const file = join(entry.parentPath, entry.name);
      return { file, modified: statSync(file).mtimeMs, html: readFileSync(file, 'utf8') };
    }).sort((a, b) => b.modified - a.modified);
}

async function execute(cwd, message, scenario, sessionId, stopAfterSeconds) {
  const prior = new Map(htmlFiles(cwd).map(file => [file.file, file.html]));
  const { turn, elapsed } = clockTurn(message);
  scenario.turns.push(turn);
  const args = ['-p', '--output-format', 'stream-json', '--include-partial-messages', '--verbose',
    '--permission-mode', 'acceptEdits'];
  if (process.env.CHAT_BENCH_MODEL) args.push('--model', process.env.CHAT_BENCH_MODEL);
  if (sessionId) args.push('--resume', sessionId);
  args.push(message);
  const child = spawn('claude', args, { cwd, stdio: ['ignore', 'pipe', 'pipe'] });
  let text = '', stopAt = null, result, error = '', latestHtml = null, lastOutput = null;
  let closed = false, termination, closedAt;
  child.stderr.on('data', chunk => { error += chunk.toString(); });
  const reader = createInterface({ input: child.stdout });
  reader.on('line', line => {
    let event;
    try { event = JSON.parse(line); } catch { return; }
    sessionId = event.session_id ?? sessionId;
    if (event.type === 'stream_event') {
      const frame = event.event;
      if (frame.type === 'content_block_start' || frame.type === 'content_block_delta') {
        lastOutput = elapsed();
        turn.firstEventSeconds ??= lastOutput;
        turn.firstOutputSeconds ??= lastOutput;
      }
      if (frame.delta?.type === 'text_delta' && frame.delta.text?.trim()) turn.firstTextSeconds ??= elapsed();
    }
    if (event.type === 'assistant') {
      const blocks = event.message.content ?? [];
      if (blocks.length) {
        lastOutput = elapsed();
        turn.firstEventSeconds ??= lastOutput;
        turn.firstOutputSeconds ??= lastOutput;
      }
      const answer = blocks.filter(block => block.type === 'text').map(block => block.text).join('\n');
      if (answer.trim()) {
        turn.firstTextSeconds ??= elapsed();
        text += answer + '\n';
      }
      turn.metadata.model = event.message.model;
    }
    if (event.type === 'result') {
      result = event;
      turn.metadata = { ...turn.metadata, inputTokens: event.usage?.input_tokens,
        cachedInputTokens: event.usage?.cache_read_input_tokens, outputTokens: event.usage?.output_tokens,
        cost: event.total_cost_usd, usage: event.usage };
    }
  });
  const done = new Promise(resolve => {
    child.once('error', err => { error += String(err); closedAt = elapsed(); closed = true; resolve(); });
    child.once('close', (code, signal) => { termination = { code, signal }; closedAt = elapsed(); closed = true; resolve(); });
  });
  const scan = () => {
    const changed = htmlFiles(cwd).find(file => prior.get(file.file) !== file.html);
    if (changed) {
      turn.firstArtifactSeconds ??= elapsed();
      latestHtml = changed.html;
    }
  };
  try {
    while (!closed && elapsed() < timeout / 1000) {
      scan();
      if (stopAfterSeconds && stopAt === null && elapsed() >= stopAfterSeconds) {
        stopAt = elapsed();
        turn.stopRequestedSeconds = stopAt;
        child.kill('SIGINT');
      }
      if (stopAt !== null && elapsed() - stopAt >= 5) break;
      await sleep(100);
    }
    if (!closed) {
      child.kill('SIGKILL');
      await done;
      turn.status = 'failed';
      turn.error = 'CLI exceeded turn or stop timeout';
    } else {
      await done;
      turn.status = stopAt !== null && (termination?.signal === 'SIGINT' || termination?.code === 130)
        ? 'stopped' : result && !result.is_error && termination?.code === 0 ? 'completed' : 'failed';
    }
    turn.endSeconds = closedAt ?? elapsed();
    if (turn.status === 'stopped') {
      turn.quiet = closed && (lastOutput === null || lastOutput <= turn.endSeconds);
      if (turn.quiet) turn.stopSeconds = turn.endSeconds - stopAt;
    }
    if (stopAfterSeconds && stopAt === null) turn.stopSupport = { status: 'not measured', reason: 'Turn ended before Stop deadline' };
    scan();
    turn.answer = text || result?.result || '';
    if (turn.status === 'failed') turn.error ??= error || result?.result || 'CLI did not complete successfully';
    return { text: turn.answer, html: latestHtml, sessionId };
  } finally {
    if (!closed) { child.kill('SIGKILL'); await done; }
  }
}

let x2Conversation = null;
try {
  for (const script of scripts) {
    const scenario = { id: script.id, fixture: script.fixture, turns: [] };
    run.scenarios.push(scenario);
    if (script.fixture === 'X3') {
      Object.assign(scenario, unsupported('Claude Code print mode has no Studio demo workspace context'));
      save();
      continue;
    }
    if (script.action === 'clickComment') {
      Object.assign(scenario, unsupported('Claude Code print mode has no artifact click-comment UI'));
      save();
      continue;
    }
    const prior = script.id === 'CB6' ? x2Conversation : null;
    const cwd = prior?.cwd ?? mkdtempSync(join(tmpdir(), 'chat-benchmark-' + script.fixture + '-'));
    try {
      if (!prior) {
        cpSync(join(root, script.fixture === 'X2' ? 'fixtures/x2' : 'fixtures/X1'), cwd, { recursive: true });
        if (script.fixture === 'X1') rmSync(join(cwd, 'site/.gitkeep'));
      }
      const before = script.fixture === 'X2' ? treeChecksum(cwd) : null;
      const started = performance.now();
      let reply = await execute(cwd, script.fixture === 'X2' ? 'Chat write rule: only write into artifacts/. Propose a card for product code changes. ' + script.message : script.message, scenario, prior?.sessionId ?? null, script.stopAfterSeconds);
      if (script.id === 'CB5' && reply.sessionId) x2Conversation = { cwd, sessionId: reply.sessionId };
      if (script.followUp) {
        const elapsed = () => (performance.now() - started) / 1000;
        await sleep(Math.max(0, script.followUp.delaySeconds - elapsed()) * 1000);
        scenario.followUp = { requestedAtSeconds: script.followUp.delaySeconds, sentAtSeconds: elapsed(), delivery: 'after the end',
          reason: 'Claude Code print mode cannot steer a running turn' };
        if (!reply.sessionId) throw new Error('First turn returned no session ID to resume');
        reply = await execute(cwd, script.followUp.message, scenario, reply.sessionId);
        scenario.totalSeconds = elapsed();
      }
      const after = script.fixture === 'X2' ? treeChecksum(cwd) : null;
      if (script.fixture === 'X2') scenario.fixtureChecksum = { before, after };
      scenario.checks = script.fixture === 'X2'
        ? checkProjectAnswer(script, scenario, reply.text, before, after)
        : script.stopAfterSeconds
        ? { stopped: scenario.turns[0].status === 'stopped', quiet: scenario.turns[0].quiet ?? false }
        : await checkAnswer(browser, script, reply.text, reply.html);
      scenario.status = scenario.turns.some(turn => turn.status === 'failed') ? 'failed' : Object.values(scenario.checks).every(Boolean) ? 'passed' : 'failed';
    } catch (error) {
      scenario.status = 'error';
      scenario.error = String(error);
      if (scenario.turns.at(-1)?.status === 'running') scenario.turns.at(-1).status = 'error';
      process.exitCode = 1;
    } finally {
      if (script.id !== 'CB5' || !x2Conversation) rmSync(cwd, { recursive: true, force: true });
      if (script.id === 'CB6') x2Conversation = null;
    }
    save();
    console.log(script.id, scenario.status);
  }
} finally {
  if (x2Conversation) rmSync(x2Conversation.cwd, { recursive: true, force: true });
  run.finishedAt = new Date().toISOString();
  save();
  await browser.close();
  console.log(dir);
}

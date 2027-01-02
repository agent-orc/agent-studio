// Run: node --test tools/studio-op/test/cli.test.mjs
//
// OP-8 (Dossier operator-agent-level): studio-op runs every working-set
// operation, never prints the token, holds one watcher at a time, and refuses
// to accept a card without green evidence. A fake Studio echoes the bearer in
// every answer, so an unredacted print would show up here.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { card, fakeToken, remoteAttempt, reviewProjection, startFakeStudio } from './fake-studio.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { grantReadToOthers } from './credential-fixtures.mjs';
import { EXIT } from '../src/exit-codes.mjs';

const bin = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'studio-op.mjs');
const token = fakeToken();
const outputs = [];
// Every temp folder this file creates; after() removes them (AGT-4734).
const folders = [];
let studio;

function makeHome(value = token, url = studio.url) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-home-'));
  folders.push(home);
  const folder = path.join(home, '.config', 'agent-studio');
  fs.mkdirSync(folder, { recursive: true, mode: 0o700 });
  // The config url is the origin the credential belongs to.
  fs.writeFileSync(path.join(folder, 'studio-op.json'), JSON.stringify({ url }));
  if (value !== null) {
    const file = path.join(folder, 'operator-token');
    writePrivateFile(file, value + '\n');
  }
  return home;
}

function environment(home, extra = {}) {
  const env = { PATH: process.env.PATH, HOME: home, USERPROFILE: home, ...extra };
  if (process.env.SystemRoot) env.SystemRoot = process.env.SystemRoot;
  return env;
}

/** Starts studio-op; resolves with its exit code and output once it ends. */
function start(args, { home, env = {} } = {}) {
  const child = spawn(process.execPath, [bin, ...args], { env: environment(home, env), windowsHide: true });
  let stdout = '';
  let stderr = '';
  child.stdout.on('data', chunk => { stdout += chunk; });
  child.stderr.on('data', chunk => { stderr += chunk; });
  const done = new Promise(resolve => child.on('close', code => {
    outputs.push({ args, stdout, stderr });
    resolve({ code, stdout, stderr, json: parseJson(stdout) });
  }));
  return { child, done, stderr: () => stderr };
}

function run(args, options) {
  return start(args, options).done;
}

function parseJson(text) {
  try { return JSON.parse(text); } catch { return null; }
}

async function until(predicate, label, timeoutMs = 10_000) {
  const deadline = Date.now() + timeoutMs;
  while (!predicate()) {
    if (Date.now() > deadline) throw new Error(`Timed out waiting for ${label}`);
    await new Promise(resolve => setTimeout(resolve, 25));
  }
}

const promptFolder = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-prompt-'));
folders.push(promptFolder);
const promptFile = path.join(promptFolder, 'prompt.md');
fs.writeFileSync(promptFile, 'Address the review finding on the parser.\n');

before(async () => {
  studio = await startFakeStudio({
    cards: {
      'DEMO-1': { card: card('DEMO-1'), projection: reviewProjection(), warming: 2 },
      'DEMO-2': { card: card('DEMO-2'), projection: reviewProjection({
        attempts: [remoteAttempt({ outcome: 'ProductFailure' })],
        blockingAspects: [{ aspect: 'code-quality', reason: 'Blocked.' }] }) },
      'DEMO-3': { card: card('DEMO-3'), projection: reviewProjection({ attempts: [] }) },
      'DEMO-6': { card: card('DEMO-6', { state: '0-backlog' }) },
      'DEMO-7': { card: card('DEMO-7', { state: '0-backlog' }) },
      'DEMO-8': { card: card('DEMO-8'), archiveNeedsOwner: true },
      'DEMO-9': { card: card('DEMO-9', { state: '2-ready' }) },
      'DEMO-10': { card: card('DEMO-10', { state: '0-backlog' }) },
      'DEMO-4': { card: card('DEMO-4', { state: '2-ready' }) },
      'DEMO-5': { card: card('DEMO-5'), projection: reviewProjection(), contentGap: true },
      'DEMO-11': { card: card('DEMO-11'), projection: reviewProjection() },
      // AGT-5228: a documentation-only concept card whose review plan had no build/test gate.
      'DEMO-12': { card: card('DEMO-12', { kind: 'concept' }), projection: reviewProjection({
        attempts: [remoteAttempt({ buildTestsResult: 'not-proven' })],
        acceptanceEvidence: { evidenceClass: 'docs-only', satisfied: true, reviewId: 'review-1',
          integrationSha: 'b'.repeat(40), reason: 'Documentation-only delivery.' } }) },
      // AGT-5490: green for the tool's own computation, but the server's hint refuses it.
      'DEMO-13': { card: card('DEMO-13'), projection: reviewProjection({ acceptanceHint: { acceptable: false,
        reasons: [{ code: 'decision-open', detail: 'The agent needs input: Which column?.', facts: [] }],
        evidence: { attemptId: 'review-1', plane: 'Remote', outcome: 'Pass', buildTests: 'passed' } } }) },
    },
  });
});

after(async () => {
  await studio.close();
  for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true });
  // No output of any command, success or refusal, carries the token.
  assert.ok(outputs.length > 15, 'the suite ran the commands it greps');
  for (const { args, stdout, stderr } of outputs) {
    assert.ok(!stdout.includes(token), `stdout of studio-op ${args.join(' ')} contains the token`);
    assert.ok(!stderr.includes(token), `stderr of studio-op ${args.join(' ')} contains the token`);
  }
});

test('every working-set command answers with JSON and exit 0', async () => {
  const home = makeHome();
  const commands = [
    ['auth', 'status'],
    ['triage'],
    ['eject', 'DEMO-4', '--project', 'Demo App'],
    ['continue', 'DEMO-4', '--prompt-file', promptFile, '--reason', 'Review finding'],
    ['move', 'DEMO-4', '5-human-review'],
    ['create', '--ready', '--project', 'Demo App', '--title', 'Follow-up from triage', '--prompt-file', promptFile],
    ['title', 'DEMO-4', 'Repaired title'],
    ['capacity'],
    ['backups'],
    ['security'],
    ['routing'],
    ['routing', 'set-step', '--step', 'aspect-code-quality', '--cli', 'codex', '--model', 'demo-model', '--thinking', 'medium', '--project', 'Demo App'],
    ['preflight', 'restart'],
    ['preflight', 'deploy'],
    ['deploy', 'plan', '--target-version', '1.2.3'],
    ['host', 'drain', 'agent-runner-01-review'],
    ['host', 'status', 'agent-runner-01-review'],
    ['host', 'resume', 'agent-runner-01-review'],
    ['log', 'append', '--project', 'Demo App', '--kind', 'did', '--text', 'Moved DEMO-4.', '--card', 'DEMO-4'],
    ['log', '--project', 'Demo App'],
  ];
  for (const command of commands) {
    const result = await run([...command, '--json'], { home });
    assert.equal(result.code, 0, `studio-op ${command.join(' ')}: ${result.stdout}${result.stderr}`);
    assert.ok(result.json?.ok, `studio-op ${command.join(' ')} prints a JSON result`);
  }
  const cardWrites = studio.requests.filter(request =>
    /^\/api\/tasks\/DEMO-4\/(move|continue|title)$/.test(request.path));
  assert.equal(cardWrites.length, 3);
  for (const request of cardWrites) assert.match(request.ifMatch ?? '', /^"r\d+"$/, `${request.path} carries the revision`);
  assert.ok(studio.requests.every(request => request.authorization === `Bearer ${token}`));
  const continued = studio.requests.find(request => request.path === '/api/tasks/DEMO-4/continue');
  assert.equal(continued.body.prompt, 'Address the review finding on the parser.\n');
  const create = studio.requests.find(request => request.method === 'POST' && request.path === '/api/tasks/');
  assert.equal(create.body.watchPath, '/demo/app');
  assert.equal(create.body.targetState, '2-ready');
  assert.equal(create.body.project, undefined, 'a display name is not a project handle of the create route');
  // AGT-4746: set-step applies directly through the step route change, not a canary preview.
  const step = studio.requests.filter(request => request.method === 'POST' && request.path.endsWith('/step-routes'));
  assert.deepEqual(step.map(request => request.path), ['/api/projects/Demo%20App/step-routes']);
  assert.deepEqual(step[0].body.steps, ['aspect-code-quality']);
});

test('post-merge lift-stop needs the Owner\'s approval; run-again asks for a fresh run (AGT-4760)', async () => {
  const home = makeHome();
  const lift = ['post-merge', 'lift-stop', '--project', 'Demo App', '--reason', 'Envelope unavailable on the claiming host', '--json'];
  const asked = await run(lift, { home });
  assert.equal(asked.code, 12, `${asked.stdout}${asked.stderr}`);
  const lifted = await run([...lift, '--approval', 'approval-1'], { home });
  assert.equal(lifted.code, 0, `${lifted.stdout}${lifted.stderr}`);
  assert.equal(lifted.json?.approvedBy, 'owner-1');
  const requests = studio.requests.filter(request => request.path.endsWith('/develop-check/lift-environment-stop'));
  assert.deepEqual(requests.map(request => request.approval), [null, 'approval-1']);
  // The approval binds the exact request, so the redeeming request repeats the same body.
  assert.deepEqual(requests[0].body, requests[1].body);
  assert.deepEqual(requests[1].body, { reason: 'Envelope unavailable on the claiming host', runId: null });
  const again = await run(['post-merge', 'run-again', '--project', 'Demo App', '--reason', 'Measure again', '--json'], { home });
  assert.equal(again.code, 0, `${again.stdout}${again.stderr}`);
  assert.ok(studio.requests.some(request => request.path === '/api/projects/Demo%20App/develop-check/fresh-run'
    && request.body?.reason === 'Measure again'));
});

// AGT-4747: a request at level click or second-factor prints its confirmation link at once.
test('a waiting request prints its confirmation link at once and --wait repeats it once the Owner approved', async () => {
  const home = makeHome();
  const lift = ['post-merge', 'lift-stop', '--project', 'Demo App', '--reason', 'Envelope gone on the claiming host'];
  const asked = await run(lift, { home });
  assert.equal(asked.code, 12, `${asked.stdout}${asked.stderr}`);
  const first = asked.stderr.split('\n')[0];
  assert.match(first, /^Waiting for the Owner: post-merge\.stop-lift at confirmation level click\. Confirm at https:\/\/studio\.example\/#\/workspace\/settings\/access\?approval=approval-1$/);
  assert.match(asked.stderr, /Settings > Access > Confirmation levels/);

  const before = studio.requests.length;
  const waited = await run([...lift, '--wait', '--json'], { home });
  assert.equal(waited.code, 0, `${waited.stdout}${waited.stderr}`);
  assert.equal(waited.json?.approvedBy, 'owner-1');
  const calls = studio.requests.slice(before)
    .filter(request => request.path.endsWith('/lift-environment-stop') || request.path.startsWith('/api/operator/approvals/'));
  assert.deepEqual(calls.map(request => [request.method, request.path.startsWith('/api/operator/approvals/') ? 'approval' : 'lift', request.approval]),
    [['POST', 'lift', null], ['GET', 'approval', null], ['POST', 'lift', 'approval-1']]);
  // The approval binds the exact request: the repeat sends the same body.
  assert.deepEqual(calls[0].body, calls[2].body);
});

test('a rejected request names the decision, the level and the switch, and does not repeat', async () => {
  const home = makeHome();
  studio.approvalStates.set('approval-1', 'rejected');
  try {
    const before = studio.requests.length;
    const refused = await run(['post-merge', 'lift-stop', '--project', 'Demo App', '--reason', 'Envelope gone again', '--wait'], { home });
    assert.equal(refused.code, 4, `${refused.stdout}${refused.stderr}`);
    assert.match(refused.stderr, /approval-rejected: .*rejected \(Not tonight\)\. Level click; the Owner changes it at Settings > Access > Confirmation levels\./);
    assert.equal(studio.requests.slice(before).filter(request => request.approval === 'approval-1').length, 0);
  } finally {
    studio.approvalStates.delete('approval-1');
  }
});

test('auth status names the role and what waits for the Owner', async () => {
  const home = makeHome();
  const status = await run(['auth', 'status'], { home });
  assert.equal(status.code, 0, status.stderr);
  assert.match(status.stdout, /Role: {8}operator-agent \(Demo App\)/);
  assert.match(status.stdout, /Waits for the Owner at click: card\.accept-override, card\.archive-override/);
  assert.match(status.stdout, /Waits for the Owner at second-factor: gate\.bypass, data\.delete/);
  assert.match(status.stdout, /Settings > Access > Confirmation levels/);
  const json = await run(['auth', 'status', '--json'], { home });
  assert.deepEqual(json.json.asksOwner, [
    { level: 'click', operations: ['card.accept-override', 'card.archive-override'] },
    { level: 'second-factor', operations: ['gate.bypass', 'data.delete'] },
  ]);
});

test('the human-readable output is redacted as well', async () => {
  const home = makeHome();
  for (const command of [['auth', 'status'], ['triage'], ['capacity'], ['backups'], ['log', '--project', 'Demo App']]) {
    const result = await run(command, { home });
    assert.equal(result.code, 0, result.stderr);
    assert.ok(result.stdout.length > 0);
  }
});

test('backups prints the backup state and its warnings from the operator route (AGT-3574)', async () => {
  const home = makeHome();
  const result = await run(['backups'], { home });
  assert.equal(result.code, 0, result.stderr);
  assert.match(result.stdout, /backups failing/);
  assert.match(result.stdout, /restore verification verified/);
  assert.match(result.stdout, /off-host sftp: current/);
  assert.match(result.stdout, /off-host archives: not-listable/);
  assert.match(result.stdout, /restored studio-backup-20261104T000000Z-def456 \(made 2026-11-04T00:00:00\+00:00\) at 2026-11-04T09:00:00\+00:00 by owner@host-b/);
  assert.match(result.stdout, /warning backup-stale: The newest good backup is 13 hours old\./);
  assert.ok(studio.requests.some(request => request.method === 'GET' && request.path === '/api/operator/backups'));
});

test('security lists ranked entries and narrows to what needs action soon', async () => {
  const home = makeHome();
  const all = await run(['security'], { home });
  assert.equal(all.code, 0, all.stderr);
  assert.match(all.stdout, /2 entries \(1 critical, 0 high, 1 medium, 0 low, 0 info\); 1 need action soon\./);
  assert.match(all.stdout, /#1 critical 95 second-factor: Owner has no second factor \[action soon\]/);
  assert.match(all.stdout, /#2 medium 50 credentials: API token ci never expires/);
  const soon = await run(['security', '--soon'], { home });
  assert.equal(soon.code, 0, soon.stderr);
  assert.doesNotMatch(soon.stdout, /never expires/);
  const allJson = await run(['security', '--json'], { home });
  assert.equal(allJson.code, 0, allJson.stderr);
  assert.equal(allJson.json.soonOnly, false);
  assert.deepEqual(allJson.json.findings.map(finding => finding.rank), [1, 2]);
  const soonJson = await run(['security', '--soon', '--json'], { home });
  assert.equal(soonJson.code, 0, soonJson.stderr);
  assert.equal(soonJson.json.soonOnly, true);
  assert.deepEqual(soonJson.json.findings.map(finding => finding.id), ['second-factor:u1'], '--soon narrows the JSON findings');
  assert.equal(soonJson.json.summary.total, 2, 'the summary keeps the installation-wide counts');
  assert.ok(studio.requests.some(request => request.method === 'GET' && request.path === '/api/security/posture'));
});

test('accept takes a documentation-only card on docs-only evidence', async () => {
  const home = makeHome();
  const accepted = await run(['accept', 'DEMO-12', '--json'], { home });
  assert.equal(accepted.code, 0, accepted.stdout + accepted.stderr);
  assert.equal(accepted.json.evidence.evidenceClass, 'docs-only');
  const move = studio.requests.find(request => request.path === '/api/tasks/DEMO-12/move');
  assert.equal(move.body.targetState, '6-completed');
  const logged = studio.requests.find(request => request.method === 'POST' && request.path === '/api/operator/log'
    && request.body.cardKeys?.includes('DEMO-12'));
  assert.match(logged.body.text, /evidence class docs-only/);
});

test('accept follows the hint of the server and keeps its codes and exit code', async () => {
  const refused = await run(['accept', 'DEMO-13', '--json'], { home: makeHome() });
  assert.equal(refused.code, 7);
  assert.equal(refused.json.error, 'accept-refused');
  assert.deepEqual(refused.json.reasons, [{ code: 'decision-open', detail: 'The agent needs input: Which column?.' }]);
  assert.ok(!studio.requests.some(request => request.path === '/api/tasks/DEMO-13/move'), 'a refused accept moves nothing');
});

test('accept refuses red and missing evidence and accepts a green card', async () => {
  const home = makeHome();
  const red = await run(['accept', 'DEMO-2', '--json'], { home });
  assert.equal(red.code, 7);
  assert.equal(red.json.error, 'accept-refused');
  assert.deepEqual(red.json.reasons.map(reason => reason.code), ['evidence-red']);
  const missing = await run(['accept', 'DEMO-3'], { home });
  assert.equal(missing.code, 7);
  assert.match(missing.stderr, /evidence-missing/);
  assert.ok(!studio.requests.some(request => /DEMO-(2|3)\/move$/.test(request.path)), 'a refused accept moves nothing');

  // Studio's own completion check refuses a card without a current content verdict.
  const gap = await run(['accept', 'DEMO-5', '--json'], { home });
  assert.equal(gap.code, 7);
  assert.deepEqual(gap.json.reasons.map(reason => reason.code), ['evidence-missing']);
  assert.match(gap.json.reasons[0].detail, /content verdict/);

  // DEMO-1 first answers twice with 202 task-index-warming; accept waits for the card.
  const green = await run(['accept', 'DEMO-1', '--json'], { home });
  assert.equal(green.code, 0, green.stdout + green.stderr);
  const move = studio.requests.find(request => request.path === '/api/tasks/DEMO-1/move');
  assert.equal(move.body.targetState, '6-completed');
  assert.ok(move.ifMatch);
  const logged = studio.requests.find(request => request.method === 'POST' && request.path === '/api/operator/log'
    && request.body.cardKeys?.includes('DEMO-1'));
  assert.equal(logged.body.kind, 'did');
  assert.match(logged.body.text, /operator verdict/i);
});

test('move refuses the accepted lane and points to accept', async () => {
  const result = await run(['move', 'DEMO-1', 'done', '--json'], { home: makeHome() });
  assert.equal(result.code, 2);
  assert.equal(result.json.error, 'use-accept');
});

// AGT-4743: archiving is routine for the operator role; it needs a reason.
test('move to the archive needs a reason and sends it', async () => {
  const home = makeHome();
  const missing = await run(['move', 'DEMO-6', '7-archive', '--json'], { home });
  assert.equal(missing.code, 2);
  assert.equal(missing.json.error, 'archive-reason-required');
  const moved = await run(['move', 'DEMO-6', 'archive', '--reason', 'Never ran; superseded by DEMO-1.', '--json'], { home });
  assert.equal(moved.code, 0, moved.stdout + moved.stderr);
  const request = studio.requests.findLast(item => item.path === '/api/tasks/DEMO-6/move');
  assert.deepEqual([request.body.targetState, request.body.reason], ['7-archive', 'Never ran; superseded by DEMO-1.']);
  assert.ok(request.ifMatch);
});

test('archive moves every named card with the reason and reports the ones the Owner keeps', async () => {
  const home = makeHome();
  const reason = 'Never ran; stale backlog from 06.12.2026.';
  const missing = await run(['archive', 'DEMO-7', '--json'], { home });
  assert.equal(missing.json.error, 'archive-reason-required');
  const result = await run(['archive', 'DEMO-7', 'DEMO-8', 'DEMO-9', '--reason', reason, '--json'], { home });
  assert.equal(result.code, 6, result.stdout + result.stderr);
  assert.deepEqual(result.json.results.map(item => [item.card, item.archived]),
    [['DEMO-7', true], ['DEMO-8', false], ['DEMO-9', true]]);
  assert.equal(result.json.results[1].error, 'archive-needs-owner');
  assert.equal(result.json.results[1].ownerRequested, true);
  for (const key of ['DEMO-7', 'DEMO-9'])
    assert.equal(studio.requests.findLast(item => item.path === `/api/tasks/${key}/move`).body.reason, reason);
  const text = await run(['archive', 'DEMO-10', '--reason', reason], { home });
  assert.equal(text.code, 0, text.stdout + text.stderr);
  assert.match(text.stdout, /DEMO-10: archived\nArchived 1 of 1 cards\./);
});

test('preflight names its blockers and exits with the preflight code', async () => {
  const blocked = await startFakeStudio({ preflightBlockers: [
    { code: 'pending-push', project: 'Demo App', subject: 'DEMO-7', detail: 'Push pending for 9 minutes.' }] });
  try {
    const home = makeHome(token, blocked.url);
    const result = await run(['preflight', 'restart'], { home });
    assert.equal(result.code, 8);
    assert.match(result.stdout + result.stderr, /pending-push.*DEMO-7/s);
  } finally { await blocked.close(); }
});

test('two concurrent watchers: the second exits with the watcher-active code', { timeout: 30_000 }, async () => {
  const homeA = makeHome();
  const first = start(['watch', '--decisions', '--session', 'first', '--json'], { home: homeA });
  let next;
  try {
    await until(() => /watching/i.test(first.stderr()), 'the first watcher to connect');
    assert.equal(studio.lease?.session, 'first');

    // Another machine: the server lease refuses it.
    const remote = await run(['watch', '--decisions', '--session', 'second', '--json'], { home: makeHome() });
    assert.equal(remote.code, 9, remote.stdout + remote.stderr);
    assert.equal(remote.json.error, 'watcher-active');
    assert.equal(remote.json.session, 'first');
    // The same machine: the local lock file refuses it before any request.
    // The existing watcher may heartbeat while the local child starts.
    const foregroundRequests = () => studio.requests.filter(request =>
      !/^\/api\/operator\/watcher\/lease\/[^/]+\/heartbeat$/.test(request.path)).length;
    const requestsBefore = foregroundRequests();
    const local = await run(['watch', '--decisions', '--json'], { home: homeA });
    assert.equal(local.code, 9);
    assert.equal(local.json.error, 'watcher-active');
    assert.equal(local.json.scope, 'local-lock');
    assert.equal(foregroundRequests(), requestsBefore);

    studio.publish('watcher.heartbeat', { project: null, cardKey: null });
    const event = studio.publish('human-review.ready', { cardKey: 'DEMO-1' });
    const result = await first.done;
    assert.equal(result.code, 21, result.stdout + result.stderr);
    assert.equal(result.json.event.type, 'human-review.ready');
    assert.equal(result.json.event.cardKey, 'DEMO-1');
    assert.equal(result.json.cursor, event.cursor);
    assert.equal(studio.lease, null, 'the watcher releases its lease on exit');
    assert.ok(!fs.existsSync(path.join(homeA, '.config', 'agent-studio', 'studio-op-watch.lock')));

    // The next watch resumes after the saved cursor and wakes on the next event.
    next = start(['watch', '--decisions', '--json'], { home: homeA });
    await until(() => /watching/i.test(next.stderr()), 'the resumed watcher');
    studio.publish('batch.red', { cardKey: null });
    const resumed = await next.done;
    assert.equal(resumed.code, 24);
    assert.equal(resumed.json.event.type, 'batch.red');
  } finally {
    for (const watcher of [first, next]) {
      if (watcher && watcher.child.exitCode === null) watcher.child.kill('SIGTERM');
      if (watcher) await watcher.done;
    }
  }
});

test('watch with a stale local lock of a dead process takes the lock', { timeout: 30_000 }, async () => {
  const home = makeHome();
  const lock = path.join(home, '.config', 'agent-studio', 'studio-op-watch.lock');
  fs.writeFileSync(lock, JSON.stringify({ pid: 2 ** 22 + 17, startedAt: '2026-11-05T09:00:00Z' }), { mode: 0o600 });
  const watcher = start(['watch', '--decisions', '--timeout', '1', '--json'], { home });
  const result = await watcher.done;
  assert.equal(result.code, 0, result.stdout + result.stderr);
  assert.equal(result.json.event, null);
  assert.equal(result.json.reason, 'timeout');
});

test('accepts the named environment token and refuses secret arguments before requests', async () => {
  const retired = ['AGENT', 'STUDIO', 'API', 'TOKEN'].join('_');
  const before = studio.requests.length;
  const environmentToken = await run(['triage', '--json'], { home: makeHome(null), env: { [retired]: token } });
  assert.equal(environmentToken.code, 0);
  const afterEnvironment = studio.requests.length;
  assert.ok(afterEnvironment > before);
  const option = await run(['triage', '--token', 'x', '--json'], { home: makeHome() });
  assert.equal(option.code, 3);
  assert.equal(option.json.error, 'token-argument-refused');
  const argument = await run(['log', 'append', '--project', 'Demo App', '--text', token, '--json'], { home: makeHome() });
  assert.equal(argument.code, 3);
  assert.equal(argument.json.error, 'token-argument-refused');
  assert.equal(studio.requests.length, afterEnvironment);
});

test('a credential goes only to its config origin: --url and STUDIO_OP_URL elsewhere are refused before any request', async () => {
  const other = await startFakeStudio({});
  try {
    const before = studio.requests.length;
    for (const [args, env] of [
      [['triage', '--url', other.url, '--json'], {}],
      [['snap', '--json'], { STUDIO_OP_URL: other.url }],
      [['triage', '--url', other.url, '--json'], { STUDIO_OP_TOKEN: token }],
    ]) {
      const result = await run(args, { home: makeHome(env.STUDIO_OP_TOKEN ? null : token), env });
      assert.equal(result.code, 3, result.stdout + result.stderr);
      assert.equal(result.json.error, 'origin-mismatch');
      assert.ok(result.json.message.includes(studio.url) && result.json.message.includes(other.url), result.json.message);
    }
    const status = await run(['auth', 'status', '--url', other.url, '--json'], { home: makeHome() });
    assert.equal(status.code, 3);
    assert.equal(status.json.server.error, 'origin-mismatch');
    assert.equal(other.requests.length, 0, 'the other Studio received no request');
    assert.equal(studio.requests.length, before, 'nothing was sent to the own Studio either');

    const invalid = await run(['snap', '--url', 'https://example.invalid', '--json'], { home: makeHome() });
    assert.equal(invalid.code, 3);
    assert.equal(invalid.json.error, 'origin-mismatch');

    // Repeating the config origin is still accepted.
    const repeated = await run(['triage', '--url', `${studio.url}/`, '--json'], { home: makeHome(), env: { STUDIO_OP_URL: studio.url } });
    assert.equal(repeated.code, 0, repeated.stdout + repeated.stderr);
    assert.equal((await run(['auth', 'status', '--json'], { home: makeHome() })).json.credential.origin, studio.url);
  } finally { await other.close(); }
});

test('refuses a token file readable by others', async () => {
  const home = makeHome();
  grantReadToOthers(path.join(home, '.config', 'agent-studio', 'operator-token'));
  const before = studio.requests.length;
  const result = await run(['auth', 'status', '--json'], { home });
  assert.equal(result.code, 3);
  assert.equal(result.json.error, 'token-file-permissions');
  assert.equal(result.json.credential.ownedByUser, true);
  assert.equal(result.json.credential.ownerOnly, false);
  assert.equal(studio.requests.length, before);
});

test('auth status reports a missing token file with ok false and exit 3', async () => {
  const result = await run(['auth', 'status', '--json'], { home: makeHome(null), env: { STUDIO_OP_URL: 'https://studio.example.test' } });
  assert.equal(result.code, 3);
  assert.equal(result.json.ok, false);
  assert.equal(result.json.credential.exists, false);
  assert.equal(result.json.server.error, 'token-file-missing');
});

test('a networked URL without a token file is refused', async () => {
  const result = await run(['triage', '--json'], { home: makeHome(null), env: { STUDIO_OP_URL: 'https://studio.example.test' } });
  assert.equal(result.code, 3);
  assert.equal(result.json.error, 'token-file-missing');
});

test('a prompt file holding a token-shaped value is refused before it is sent', async () => {
  const leaking = path.join(path.dirname(promptFile), 'leaking.md');
  fs.writeFileSync(leaking, `Use ${fakeToken('sat')} to log in.\n`);
  const result = await run(['continue', 'DEMO-4', '--prompt-file', leaking, '--json'], { home: makeHome() });
  assert.equal(result.code, 2);
  assert.equal(result.json.error, 'token-in-content');
});

test('usage errors and help', async () => {
  const home = makeHome();
  const unknown = await run(['frobnicate', '--json'], { home });
  assert.equal(unknown.code, 2);
  assert.equal(unknown.json.error, 'unknown-command');
  const help = await run(['--help'], { home });
  assert.equal(help.code, 0);
  assert.match(help.stdout, /studio-op watch/);
  assert.match(help.stdout, /studio-op reoffer\s+reoffer KEY/);
  assert.match(help.stdout, /studio-op top\s+.*Refuses cards outside Backlog or Ready.*live run lease.*pending completion/);
});

// A reader that stops early (`studio-op ... | head`) closes stdout; the next write then answers
// EPIPE. Before this fix an unhandled EPIPE crashed the process with a stack trace (exit 1).
test('a closed stdout pipe exits cleanly instead of crashing with an EPIPE stack trace',
  { skip: process.platform === 'win32' && 'POSIX pipe semantics only' }, async () => {
    const home = makeHome();
    const child = spawn(process.execPath, [bin, '--version'], { env: environment(home), windowsHide: true });
    let stderr = '';
    child.stderr.on('data', chunk => { stderr += chunk; });
    // Close the read end before studio-op writes anything, so its write answers EPIPE.
    child.stdout.destroy();
    const code = await new Promise(resolve => child.on('close', resolve));
    assert.equal(code, 0, `a closed reader should not fail this process:\n${stderr}`);
    assert.ok(!/EPIPE|Unhandled 'error' event/.test(stderr), `an EPIPE crashed studio-op instead of exiting cleanly:\n${stderr}`);
  });

// A closed stderr pipe must not turn a failing command into a false success: the EPIPE from
// writing the refusal is the reader's failure, not studio-op's answer.
test('a closed stderr pipe during a failing command keeps the failing exit code',
  { skip: process.platform === 'win32' && 'POSIX pipe semantics only' }, async () => {
    const home = makeHome();
    const child = spawn(process.execPath, [bin, 'frobnicate'], { env: environment(home), windowsHide: true });
    let stdout = '';
    child.stdout.on('data', chunk => { stdout += chunk; });
    // Close the read end before studio-op writes its refusal, so that write answers EPIPE.
    child.stderr.destroy();
    const code = await new Promise(resolve => child.on('close', resolve));
    assert.equal(code, EXIT.USAGE, `a closed stderr pipe must not mask the unknown-command failure:\n${stdout}`);
  });

test('routing rejects an unknown subcommand before reading Studio', async () => {
  const requestsBefore = studio.requests.length;
  const result = await run(['routing', 'frobnicate', '--json'], { home: makeHome() });
  assert.equal(result.code, 2, result.stdout + result.stderr);
  assert.equal(result.json.command, 'routing frobnicate');
  assert.equal(result.json.error, 'unknown-command');
  assert.equal(studio.requests.length, requestsBefore);
});

function articleFile(name, { summary = '29 cards wait for you: 24 can be accepted, 4 need your decision, 1 gets rework.',
  body = '## Waiting\n\n- AGT-1 can be accepted.\n', extra = '' } = {}) {
  const file = path.join(path.dirname(promptFile), name);
  fs.writeFileSync(file, [
    '---',
    'scope: project:PROJ-002',
    'slug: decision-notes',
    'title: "Decision notes: 10 November"',
    `summary: ${summary}`,
    'kind: decision-brief',
    'sources:',
    '  - card:AGT-3714',
    '  - dossier:docs/dossiers/magazine.md',
    '  - batch:batch-17',
    extra,
    '---',
    '',
    body,
  ].filter(line => line !== null).join('\n'));
  return file;
}

test('magazine publish creates an article once, then refreshes it with the revision it read (MAG-1)', async () => {
  const home = makeHome();
  const file = articleFile('decision-notes.md', { extra: 'teamMember: Editor' });
  const created = await run(['magazine', 'publish', file, '--json'], { home });
  assert.equal(created.code, 0, created.stdout + created.stderr);
  assert.equal(created.json.created, true);
  assert.equal(created.json.revision, 1);
  const firstPut = studio.requests.filter(request => request.method === 'PUT' && request.path.startsWith('/api/magazine/')).at(-1);
  assert.equal(firstPut.path, '/api/magazine/project:PROJ-002/decision-notes');
  assert.equal(firstPut.ifMatch, null);
  assert.equal(firstPut.body.kind, 'decision-brief');
  assert.equal(firstPut.body.title, 'Decision notes: 10 November');
  assert.equal(firstPut.body.teamMember, 'Editor');
  assert.deepEqual(firstPut.body.sources, [
    { kind: 'card', ref: 'AGT-3714' }, { kind: 'dossier', ref: 'docs/dossiers/magazine.md' }, { kind: 'batch', ref: 'batch-17' }]);
  assert.equal(firstPut.body.body, '## Waiting\n\n- AGT-1 can be accepted.\n');

  const updatedFile = articleFile('decision-notes.md', {
    body: '## Waiting\n\nAll accepted.\n', extra: 'persona: Reviewing Editor',
  });
  const refreshed = await run(['magazine', 'publish', updatedFile], { home });
  assert.equal(refreshed.code, 0, refreshed.stderr);
  assert.match(refreshed.stdout, /Refreshed project:PROJ-002\/decision-notes at revision 2\./);
  const secondPut = studio.requests.filter(request => request.method === 'PUT' && request.path.startsWith('/api/magazine/')).at(-1);
  assert.equal(secondPut.ifMatch, '"1"');
  assert.equal(secondPut.body.teamMember, 'Reviewing Editor');
  assert.equal(studio.articles.get('project:PROJ-002/decision-notes').length, 2);
});

test('magazine publish reports a stale revision as a conflict and refuses what Studio would refuse', async () => {
  const home = makeHome();
  const file = articleFile('race.md', { extra: 'teamMember: Editor' });
  const created = await run(['magazine', 'publish', file, '--slug', 'race-notes'], { home });
  assert.equal(created.code, 0, created.stdout + created.stderr);
  // A writer that lands between the read and the write makes Studio answer 409.
  studio.articleRaces.add('project:PROJ-002/race-notes');
  const conflict = await run(['magazine', 'publish', file, '--slug', 'race-notes', '--json'], { home });
  assert.equal(conflict.code, 6);
  assert.equal(conflict.json.error, 'revision-conflict');
  assert.equal(conflict.json.status, 409);
  assert.equal(studio.articles.get('project:PROJ-002/race-notes').length, 2);

  const oversized = await run(['magazine', 'publish', articleFile('big.md', { body: 'x'.repeat(256 * 1024 + 1) }), '--json'], { home });
  assert.equal(oversized.code, 2);
  assert.equal(oversized.json.error, 'magazine-body-too-large');

  const leaking = await run(['magazine', 'publish', articleFile('leak.md', { body: `Token ${fakeToken('api')}\n` }), '--json'], { home });
  assert.equal(leaking.code, 2);
  assert.equal(leaking.json.error, 'token-in-content');

  const unknownKey = await run(['magazine', 'publish', articleFile('typo.md', { extra: 'tittle: Oops' }), '--json'], { home });
  assert.equal(unknownKey.code, 2);
  assert.equal(unknownKey.json.error, 'front-matter-invalid');

  const foreign = await run(['magazine', 'publish', file, '--scope', 'project:FOREIGN', '--json'], { home });
  assert.equal(foreign.code, 4);
});

// AGT-4734 item 1: a global option before the command used to print the help text and exit 0.
test('global options before the command parse like after it; another leading option is a usage error', async () => {
  const home = makeHome();
  const accepted = await run(['--json', 'accept', 'DEMO-11'], { home });
  assert.equal(accepted.code, 0, accepted.stdout + accepted.stderr);
  assert.equal(accepted.json.accepted, true);
  assert.equal(studio.requests.findLast(request => request.path === '/api/tasks/DEMO-11/move').body.targetState, '6-completed');
  const withUrl = await run(['--url', studio.url, '--json', 'triage'], { home });
  assert.equal(withUrl.code, 0, withUrl.stdout + withUrl.stderr);
  assert.equal(withUrl.json.command, 'triage');
  const before = studio.requests.length;
  for (const args of [['--frobnicate', 'accept', 'DEMO-11'], ['--project', 'Demo App', 'accept', 'DEMO-11', '--json']]) {
    const refused = await run(args, { home });
    assert.equal(refused.code, 2, refused.stdout + refused.stderr);
    assert.doesNotMatch(refused.stdout, /Usage: studio-op/, 'a leading unknown option never prints the help text');
  }
  assert.equal(studio.requests.length, before, 'a usage error sends nothing');
  assert.equal((await run(['--version'], { home })).stdout.trim(), '1.0.0');
});

// AGT-4734 item 2: one exit code table; a Studio 401 and a 404 no longer share a code with credential setup errors.
test('a Studio 401 exits 15, a missing card 5, and only a local credential refusal exits 3', async () => {
  const home = makeHome();
  const ended = await run(['get', '/api/test/unauthenticated', '--json'], { home });
  assert.equal(ended.code, 15, ended.stdout + ended.stderr);
  assert.equal(ended.json.error, 'session-ended');
  const missing = await run(['card', 'DEMO-404', '--json'], { home });
  assert.equal(missing.code, 5, missing.stdout + missing.stderr);
  const refused = await run(['card', 'DEMO-1', '--json'], { home: makeHome(null), env: { STUDIO_OP_URL: 'https://studio.example.test' } });
  assert.equal(refused.code, 3);
});

test('deploy integration switch window sends its expiry and preserves the busy result', async () => {
  const expiry = '2026-12-10T00:00:00Z';
  const result = await run(['deploy', 'integration-switch-window', '--until', expiry, '--json'], { home: makeHome() });
  assert.equal(result.code, 0, result.stdout + result.stderr);
  assert.equal(result.json.supported, true);
  assert.equal(result.json.gateBusy, true);
  assert.deepEqual(studio.requests.findLast(request => request.path === '/api/operator/deploy/integration-switch-window').body,
    { untilUtc: expiry });
});

// AGT-4734 item 7.
test('deploy plan refuses an operator request file that is not JSON with a usage error', async () => {
  const file = path.join(promptFolder, 'operator-request.json');
  fs.writeFileSync(file, '{ not json');
  const result = await run(['deploy', 'plan', '--target-version', '1.2.3', '--operator-request', file, '--json'], { home: makeHome() });
  assert.equal(result.code, 2, result.stdout + result.stderr);
  assert.equal(result.json.error, 'invalid-json');
});

// AGT-4734 item 4: 401 and 403 lose the lease at once; a 5xx is retried, then the watch gives the lease up.
for (const [label, answers, reason] of [['401', [401], 'session-ended'], ['403', [403], 'permission-denied'],
  ['repeated 5xx', [500, 500, 500, 500, 500], 'heartbeat-failed']]) test(`a heartbeat ${label} ends the decision watch with the lease code`, { timeout: 30_000 }, async () => {
  const home = makeHome();
  studio.heartbeats.push(...answers);
  const result = await run(['watch', '--decisions', '--json'], { home });
  assert.equal(result.code, 28, result.stdout + result.stderr);
  assert.equal(result.json.reason, reason);
  if (answers.length > 1) assert.equal((result.stderr.match(/Heartbeat failed/g) ?? []).length, answers.length - 1);
  assert.equal(studio.heartbeats.length, 0);
  assert.equal(studio.lease, null, 'the watch releases the lease it still holds');
  assert.ok(!fs.existsSync(path.join(home, '.config', 'agent-studio', 'studio-op-watch.lock')));
});

test('a single heartbeat 5xx is retried and the decision watch goes on', { timeout: 30_000 }, async () => {
  const home = makeHome();
  studio.heartbeats.push(503);
  const watcher = start(['watch', '--decisions', '--json'], { home });
  await until(() => /Heartbeat failed \(http-503\)/.test(watcher.stderr()), 'the failed heartbeat');
  await until(() => studio.heartbeats.length === 0 && studio.requests.filter(request => request.path.endsWith('/heartbeat')).length > 0, 'the retry');
  await new Promise(resolve => setTimeout(resolve, 2500));
  studio.publish('escalation.opened', { cardKey: 'DEMO-1' });
  const result = await watcher.done;
  assert.equal(result.code, 20, result.stdout + result.stderr);
});

// AGT-4734 acceptance: studio-op.md is the one place for usage; it names every command and every exit code.
test('studio-op.md has a row for every command in --help and documents every exit code', async () => {
  const doc = fs.readFileSync(new URL('../../../docs/operations/setup/studio-op.md', import.meta.url), 'utf8');
  const help = await run(['--help'], { home: makeHome() });
  const names = [...help.stdout.matchAll(/^ {2}studio-op (.+?) {2,}\S/gm)].map(match => match[1]);
  assert.ok(names.length > 40, `help lists the commands (${names.length})`);
  const firstCells = doc.split('\n').filter(line => line.startsWith('| `')).map(line => line.split(/(?<!\\)\|/)[1]);
  for (const name of [...names, '--version'])
    assert.ok(firstCells.some(cell => new RegExp('`' + name.replace(/[-]/g, '\\-') + '[ `]').test(cell)), `studio-op.md has no row for ${name}`);
  const table = doc.slice(doc.indexOf('## Exit codes'), doc.indexOf('## Not included'));
  for (const [name, code] of Object.entries(EXIT))
    assert.match(table, new RegExp(`^\\| ${code} \\|`, 'm'), `exit code ${code} (${name}) is documented`);
});

// AGT-4782: attempts, park, unpark, brief, delete and summary, replaying 6 and 7 December 2026:
// AGT-4745's earlier run owned a pending completion found only in the API log, the card was held
// by moving it to Backlog while its run was live, an 8 KB brief went in as one JSON argument, the
// duplicate AGT-4755 waited for the Owner to delete it, and summaries went into the brief instead.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { briefDiff } from '../src/card-ops.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { card, fakeToken, startFakeStudio } from './fake-studio.mjs';

const lease = (executor, acquiredAt, expiresAt) => ({ leaseId: `lease-${executor}`, fence: 3, authorityEpoch: 1,
  executorId: `${executor}-id`, hostId: executor, acquiredAt, expiresAt, lastHeartbeat: acquiredAt, executorDisplayName: executor });

const pendingProjection = {
  taskKey: 'AGT-4745', authorityEpoch: 1, legacyTask: false,
  currentRunAttempt: { attemptId: 'run_6a655e75', state: 'completed' },
  currentReviewSubject: null, currentReviewAttempt: null,
  runAttempts: [
    { attemptId: 'run_6a655e75', taskKey: 'AGT-4745', state: 'completed', createdAt: '2026-12-06T21:40:00Z',
      lease: lease('kori-coding', '2026-12-06T21:40:05Z', '2026-12-06T22:15:00Z'), terminalAt: '2026-12-06T22:12:00Z',
      terminalOutcome: 'succeeded', terminalReason: null, resultSha: 'a'.repeat(40), completionPending: true,
      completionPendingSince: '2026-12-06T22:12:00Z',
      resultEnvelope: { immutableRemoteRef: 'refs/heads/agent-studio/results/run_6a655e75/fence-3/aaaa' } },
    { attemptId: 'run_1f00aa01', taskKey: 'AGT-4745', state: 'failed', createdAt: '2026-12-06T20:00:00Z',
      lease: null, terminalAt: '2026-12-06T20:05:00Z', terminalOutcome: 'failed', terminalReason: 'runner-lost' },
  ],
  reviewAttempts: [
    { attemptId: 'review_77', taskKey: 'AGT-4745', state: 'leased', createdAt: '2026-12-06T22:20:00Z', sourceRunAttemptId: 'run_6a655e75',
      lease: lease('agent-runner-01-review', '2026-12-06T22:20:10Z', '2026-12-06T22:50:10Z'), outcome: null,
      subject: { resultRef: 'refs/heads/agent-studio/results/run_6a655e75/fence-3/aaaa', expectedResultSha: 'a'.repeat(40) } },
  ],
};

const liveProjection = key => ({ taskKey: key, authorityEpoch: 1, legacyTask: false,
  currentRunAttempt: { attemptId: 'run_live', state: 'leased' }, currentReviewSubject: null, currentReviewAttempt: null,
  runAttempts: [{ attemptId: 'run_live', taskKey: key, state: 'leased', createdAt: '2026-12-07T09:00:00Z',
    lease: lease('kori-coding', '2026-12-07T09:00:05Z', '2026-12-07T09:30:05Z') }], reviewAttempts: [] });

const briefFindings = {
  status: 'findings', hash: 'brief-hash',
  findings: [
    { item: 'Acceptance criteria', quote: 'It should work.', proposal: 'Name the expected result.' },
    { item: 'Scope', quote: 'Update the page.', proposal: 'Name the page to update.' },
  ],
};

function assertBriefFindings(text) {
  for (const { item, quote, proposal } of briefFindings.findings) {
    assert.ok(text.includes(item), text);
    assert.ok(text.includes(quote), text);
    assert.ok(text.includes(proposal), text);
  }
}

async function fixture(t, cards) {
  const studio = await startFakeStudio({ cards });
  const token = fakeToken();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-card-ops-'));
  const tokenFile = path.join(home, 'credential');
  writePrivateFile(tokenFile, token);
  const folder = path.join(home, '.config', 'agent-studio');
  fs.mkdirSync(folder, { recursive: true, mode: 0o700 });
  fs.writeFileSync(path.join(folder, 'studio-op.json'), JSON.stringify({ url: studio.url }));
  t.after(async () => { await studio.close(); fs.rmSync(home, { recursive: true, force: true }); });
  async function run(args, { json = true } = {}) {
    let stdout = '', stderr = '';
    const code = await main([...args, ...(json ? ['--json'] : []), '--token-file', tokenFile], {
      home, env: { STUDIO_OP_URL: studio.url }, stdout: { write: value => { stdout += value; } }, stderr: { write: value => { stderr += value; } },
    });
    assert.ok(!stdout.includes(token) && !stderr.includes(token), 'no output exposes the token');
    return { code, stdout, stderr, data: json && stdout ? JSON.parse(stdout) : null };
  }
  const writes = () => studio.requests.filter(request => !['GET', 'POST'].includes(request.method)
    || (request.method === 'POST' && !request.path.endsWith('/attention')));
  return { studio, home, run, writes };
}

test('Ready move reports a brief-check hold after repeated pending reads', async t => {
  const { run, studio, writes } = await fixture(t, { 'AGT-4900': {
    card: card('AGT-4900', { state: '1-preparation', briefCheck: { status: 'pending' } }),
    detailReads: [{}, {}, {}, { state: '1-preparation', briefCheck: briefFindings }],
  } });
  const output = await run(['move', 'AGT-4900', '2-ready', '--project', 'Demo App'], { json: false });
  assert.equal(output.code, 16, output.stdout + output.stderr);
  assert.match(output.stdout, /AGT-4900.*1-preparation.*brief check/i);
  assert.ok(output.stdout.split('\n')[0].endsWith(` ${studio.url}/#/tasks/AGT-4900`));
  assertBriefFindings(output.stdout);
  assert.equal(writes().length, 1, 'polling only reads the card');
  const reads = studio.requests.filter(request => request.method === 'GET');
  assert.equal(reads.length, 4);
  assert.ok(reads.every(request => request.path === '/api/tasks/AGT-4900' && request.query.project === 'Demo App'));
});

test('Ready move reports an unresolved running check after the wait and exits 0', async t => {
  const { run, studio } = await fixture(t, { 'AGT-4901': {
    card: card('AGT-4901', { state: '1-preparation', briefCheck: { status: 'running' } }),
  } });
  const started = performance.now();
  const output = await run(['move', 'AGT-4901', '2-ready'], { json: false });
  assert.equal(output.code, 0, output.stderr);
  assert.match(output.stdout, /AGT-4901.*2-ready.*brief check.*unresolved/i);
  assert.ok(output.stdout.trimEnd().endsWith(` ${studio.url}/#/tasks/AGT-4901`));
  assert.ok(performance.now() - started >= 14_900);
  assert.ok(studio.requests.filter(request => request.method === 'GET').length > 2);
});

test('Ready move reports the observed later lane and settled brief check in JSON', async t => {
  const briefCheck = { status: 'pass', findings: [] };
  const { run, studio } = await fixture(t, { 'AGT-4904': {
    card: card('AGT-4904', { state: '1-preparation', briefCheck: { status: 'running' } }),
    detailReads: [{}, {}, { state: '3-progress', briefCheck }],
  } });
  const output = await run(['move', 'ready', 'AGT-4904']);
  assert.equal(output.code, 0, output.stderr);
  const { answer, ...outcome } = output.data.items[0].answer;
  assert.deepEqual(outcome, { card: 'AGT-4904', lane: '3-progress', briefCheck, briefCheckUnresolved: false,
    link: `${studio.url}/#/tasks/AGT-4904` });
  assert.equal(answer.moved, true);
});

test('move prints the sentence of the Studio when the delivery is already being merged', async t => {
  const moveNotice = 'This delivery is already being merged into develop. Moving the card does not stop it.';
  const { run } = await fixture(t, {
    'AGT-5487': { card: card('AGT-5487', { state: '4-auto-review' }), moveNotice },
    'AGT-5488': { card: card('AGT-5488', { state: '4-auto-review' }) },
    'AGT-5489': { card: card('AGT-5489', { state: '4-auto-review' }), moveNotice, detailReads: [{}, {}] },
  });
  const plain = await run(['move', '5e-escalated', 'AGT-5487', 'AGT-5488'], { json: false });
  assert.equal(plain.code, 0, plain.stderr);
  const lines = plain.stdout.trimEnd().split('\n');
  assert.equal(lines.length, 3, 'only the card with a started merge gets the sentence');
  assert.match(lines[0], /^AGT-5487 done/);
  assert.equal(lines[1], moveNotice);
  assert.match(lines[2], /^AGT-5488 done/);

  const ready = await run(['move', '2-ready', 'AGT-5489'], { json: false });
  assert.equal(ready.code, 0, ready.stderr);
  assert.ok(ready.stdout.includes(moveNotice), 'a Ready move keeps the sentence next to the brief check');

  const json = await run(['move', '5e-escalated', 'AGT-5487']);
  assert.equal(json.data.items[0].answer.notice, moveNotice);
});

test('card shows brief-check status and findings and preserves the brief-check record in JSON', async t => {
  const pass = { status: 'pass', findings: [] };
  const keys = ['AGT-4900', 'AGT-4901', 'AGT-4904'];
  const { run } = await fixture(t, {
    'AGT-4900': { card: card('AGT-4900', { state: '1-preparation', briefCheck: briefFindings }) },
    'AGT-4901': { card: card('AGT-4901', { briefCheck: pass }) },
    'AGT-4904': { card: card('AGT-4904') },
  });
  const plain = await run(['card', ...keys], { json: false });
  assert.equal(plain.code, 0, plain.stderr);
  const [held, rest] = plain.stdout.split('\nAGT-4901 ');
  assert.match(held, /^AGT-4900 .* brief=findings\(2\) link=\S+$/m);
  assertBriefFindings(held);
  assert.match(rest, /^[^\n]* brief=pass\(0\) link=\S+\nAGT-4904 .* brief=-\(0\) link=\S+\n$/);
  const json = await run(['card', ...keys]);
  assert.deepEqual(json.data.cards.map(summary => summary.briefCheck), [briefFindings, pass, null]);
});

test('attempts lists current and earlier attempts with runner, lease, pending completion and result branch', async t => {
  const { run } = await fixture(t, { 'AGT-4745': { card: card('AGT-4745', { state: '2-ready' }), attempts: pendingProjection } });
  const result = await run(['attempts', 'AGT-4745']);
  assert.equal(result.code, 0, result.stderr);
  assert.deepEqual(result.data.attempts.map(row => [row.kind, row.attemptId, row.current, row.state]),
    [['run', 'run_6a655e75', true, 'completed'], ['run', 'run_1f00aa01', false, 'failed'], ['review', 'review_77', false, 'leased']]);
  const pending = result.data.attempts[0];
  assert.equal(pending.runner, 'kori-coding');
  assert.equal(pending.startedAt, '2026-12-06T21:40:05Z');
  assert.equal(pending.leaseExpiresAt, '2026-12-06T22:15:00Z');
  assert.equal(pending.completionPending, true);
  assert.equal(pending.completionPendingSince, '2026-12-06T22:12:00Z');
  assert.equal(pending.resultBranch, 'refs/heads/agent-studio/results/run_6a655e75/fence-3/aaaa');
  assert.equal(result.data.attempts[1].terminalReason, 'runner-lost');

  const text = (await run(['attempts', 'AGT-4745'], { json: false })).stdout;
  assert.match(text, /^\* run run_6a655e75 completed succeeded runner=kori-coding started=2026-12-06T21:40:05Z lease-expires=2026-12-06T22:15:00Z pending=yes since 2026-12-06T22:12:00Z$/m);
  assert.match(text, /^ {4}branch=refs\/heads\/agent-studio\/results\/run_6a655e75\/fence-3\/aaaa reason=-$/m);
  assert.match(text, /^Completion pending: run run_6a655e75 since 2026-12-06T22:12:00Z; the claim skips AGT-4745 until it settles\.$/m);
});

test('attempts of a card without attempts says so and falls back to the task key of a legacy card', async t => {
  const legacy = { ...pendingProjection, taskKey: '/demo/app::agt-4746' };
  // The fake answers the card key with no attempts and the legacy task key with its record.
  const { run, studio } = await fixture(t, {
    'AGT-4746': { card: card('AGT-4746', { state: '0-backlog', taskKey: '/demo/app::agt-4746' }), attempts: legacy,
      attemptsKey: '/demo/app::agt-4746' },
    'AGT-4755': { card: card('AGT-4755', { state: '0-backlog' }) },
  });
  const empty = await run(['attempts', 'AGT-4755'], { json: false });
  assert.equal(empty.code, 0, empty.stderr);
  assert.match(empty.stdout, /^AGT-4755 has no run or review attempt \(legacy card\)\.$/m);
  const fallback = await run(['attempts', 'AGT-4746']);
  assert.equal(fallback.code, 0, fallback.stderr);
  assert.equal(fallback.data.attempts.length, 3);
  assert.ok(studio.requests.some(request => request.path === `/api/attempts/tasks/${encodeURIComponent('/demo/app::agt-4746')}`));
});

test('park holds a Ready card in its lane with a reason; card shows it; unpark releases it', async t => {
  const { run, studio, writes } = await fixture(t, { 'DEMO-7': { card: card('DEMO-7', { state: '2-ready' }) } });
  const parked = await run(['park', 'DEMO-7', '--reason', 'Hold until AGT-4774 lands']);
  assert.equal(parked.code, 0, parked.stderr);
  assert.equal(parked.data.parked.reason, 'Hold until AGT-4774 lands');
  assert.equal(parked.data.stopped, false);
  const park = studio.requests.find(request => request.path === '/api/tasks/DEMO-7/park');
  assert.deepEqual(park.body, { reason: 'Hold until AGT-4774 lands' });
  assert.match(park.ifMatch, /^"r\d+"$/, 'the park is a fenced card write');
  assert.ok(!writes().some(request => request.path.endsWith('/move')), 'parking never moves the card');

  const shown = await run(['card', 'DEMO-7'], { json: false });
  assert.match(shown.stdout, /^DEMO-7 2-ready .* parked=Hold until AGT-4774 lands /m);

  const unparked = await run(['unpark', 'DEMO-7'], { json: false });
  assert.equal(unparked.code, 0, unparked.stderr);
  assert.equal(unparked.stdout.trim(), 'Unparked DEMO-7; it is offered to dispatch again in 2-ready.');
  assert.equal((await run(['unpark', 'DEMO-7'], { json: false })).stdout.trim(), 'DEMO-7 was not parked.');
});

// AGT-5029: on 13 December 2026 the Owner asked for a way to say "this card has to run alone in the project".
test('exclusive on marks a card to run alone with a reason; card shows it; exclusive off clears it', async t => {
  const { run, studio, writes } = await fixture(t, { 'DEMO-7': { card: card('DEMO-7', { state: '2-ready' }) } });
  const marked = await run(['exclusive', 'DEMO-7', 'on', '--reason', 'Migration touches every module']);
  assert.equal(marked.code, 0, marked.stderr);
  assert.equal(marked.data.exclusive.reason, 'Migration touches every module');
  assert.equal(marked.data.exclusive.by, 'service-account:demo');
  const write = studio.requests.find(request => request.path === '/api/tasks/DEMO-7/exclusive');
  assert.equal(write.method, 'PUT');
  assert.deepEqual(write.body, { exclusive: true, reason: 'Migration touches every module' });
  assert.match(write.ifMatch, /^"r\d+"$/, 'the mark is a fenced card write');
  assert.ok(!writes().some(request => request.path.endsWith('/move')), 'marking never moves the card');

  const shown = await run(['card', 'DEMO-7'], { json: false });
  assert.match(shown.stdout, /^DEMO-7 2-ready .* exclusive=Migration touches every module \(by service-account:demo at 2026-12-13T10:00:00Z\) link=\S+$/m);
  const json = await run(['card', 'DEMO-7']);
  assert.equal(json.data.cards[0].exclusive.reason, 'Migration touches every module');

  const cleared = await run(['exclusive', 'DEMO-7', 'off'], { json: false });
  assert.equal(cleared.code, 0, cleared.stderr);
  assert.equal(cleared.stdout.trim(), 'DEMO-7 no longer runs alone; other cards of its project may run beside it.');
  const clear = studio.requests.filter(request => request.path === '/api/tasks/DEMO-7/exclusive').at(-1);
  assert.deepEqual(clear.body, { exclusive: false });
  assert.doesNotMatch((await run(['card', 'DEMO-7'], { json: false })).stdout, /exclusive=/);
  assert.equal((await run(['exclusive', 'DEMO-7', 'off'], { json: false })).stdout.trim(), 'DEMO-7 was not marked to run alone.');
});

test('improvement names the loss and target of a card; --clear removes it', async t => {
  const { run, studio, writes } = await fixture(t, { 'DEMO-7': { card: card('DEMO-7', { state: '2-ready' }) } });
  const set = await run(['improvement', 'DEMO-7', '--loss', 'coding.build', '--target', '20'], { json: false });
  assert.equal(set.code, 0, set.stderr);
  assert.equal(set.stdout.trim(), 'DEMO-7 should reduce coding.build to 20 minutes per card; it was 29.4 on 2026-12-27.');
  const write = studio.requests.find(request => request.path === '/api/tasks/DEMO-7/improvement');
  assert.equal(write.method, 'PUT');
  assert.deepEqual(write.body, { lossKey: 'coding.build', targetMinutesPerCard: 20 });
  assert.match(write.ifMatch, /^"r\d+"$/, 'the field is a fenced card write');

  const cleared = await run(['improvement', 'DEMO-7', '--clear']);
  assert.equal(cleared.code, 0, cleared.stderr);
  assert.equal(cleared.data.improvement, null);
  assert.deepEqual(writes().map(request => request.method), ['PUT', 'DELETE']);

  const unknown = await run(['improvement', 'DEMO-7', '--loss', 'coding.unknown', '--target', '20'], { json: false });
  assert.notEqual(unknown.code, 0);
  assert.match(unknown.stderr, /Known keys: coding\.build/);
});

test('improvement needs a loss and a target or --clear, before any request', async t => {
  const { run, studio } = await fixture(t, { 'DEMO-7': { card: card('DEMO-7', { state: '2-ready' }) } });
  for (const args of [['improvement', 'DEMO-7'], ['improvement', 'DEMO-7', '--loss', 'coding.build'],
    ['improvement', 'DEMO-7', '--target', '20'], ['improvement', 'DEMO-7', '--loss', 'coding.build', '--target', 'few'],
    ['improvement', 'DEMO-7', '--loss', 'coding.build', '--target', '-1'],
    ['improvement', 'DEMO-7', '--clear', '--target', '20'], ['improvement', '--clear']])
    assert.equal((await run(args)).code, 2, args.join(' '));
  assert.equal(studio.requests.length, 0);
});

test('exclusive needs on with a one-line reason or off, before any request', async t => {
  const { run, studio } = await fixture(t, { 'DEMO-7': { card: card('DEMO-7', { state: '2-ready' }) } });
  for (const args of [['exclusive', 'DEMO-7'], ['exclusive', 'DEMO-7', 'on'], ['exclusive', 'DEMO-7', 'on', '--reason', 'short'],
    ['exclusive', 'DEMO-7', 'on', '--reason', 'first line\nsecond line'], ['exclusive', 'DEMO-7', 'maybe'],
    ['exclusive', 'DEMO-7', 'off', '--reason', 'No longer needed here'], ['exclusive', 'on', '--reason', 'Migration touches every module']])
    assert.equal((await run(args)).code, 2, args.join(' '));
  assert.equal(studio.requests.length, 0);
});

test('park refuses a live run without --stop, and with --stop stops it, waits, then parks', async t => {
  const entry = { card: card('AGT-4745', { state: '3-progress' }), attempts: liveProjection('AGT-4745') };
  const { run, studio } = await fixture(t, { 'AGT-4745': entry });
  const refused = await run(['park', 'AGT-4745', '--reason', 'Hold the duplicate run']);
  assert.equal(refused.code, 6);
  assert.equal(refused.data.error, 'run-live');
  assert.match(refused.data.message, /run_live.*--stop/);
  assert.ok(!studio.requests.some(request => request.path.endsWith('/park') || request.path.endsWith('/stop')), 'nothing is written');

  // The server still sees the run for one more park after the stop.
  entry.liveRuns = 1;
  const stopped = await run(['park', 'AGT-4745', '--reason', 'Hold the duplicate run', '--stop']);
  assert.equal(stopped.code, 0, stopped.stderr);
  assert.equal(stopped.data.stopped, true);
  assert.match(stopped.stderr, /Waiting for the run of AGT-4745 to stop before parking\./);
  const order = studio.requests.filter(request => request.method === 'POST' && !request.path.endsWith('/attention')).map(request => request.path);
  assert.deepEqual(order, ['/api/tasks/AGT-4745/stop', '/api/tasks/AGT-4745/park', '/api/tasks/AGT-4745/park']);
});

test('park needs a one-line reason and refuses a token-shaped one before any request', async t => {
  const { run, studio } = await fixture(t, { 'DEMO-7': { card: card('DEMO-7', { state: '2-ready' }) } });
  for (const args of [['park', 'DEMO-7'], ['park', 'DEMO-7', '--reason', 'short'], ['park', 'DEMO-7', '--reason', 'first line\nsecond line'],
    ['park', '--reason', 'Hold until AGT-4774 lands']])
    assert.equal((await run(args)).code, 2, args.join(' '));
  // A token-shaped argument is refused before any command runs.
  assert.equal((await run(['park', 'DEMO-7', '--reason', `held: ${fakeToken()}`])).code, 3);
  assert.equal(studio.requests.length, 0);
});

test('brief prints the brief; --file replaces it with a fenced write and prints a short diff', async t => {
  const entry = { card: card('AGT-4744', { state: '2-ready' }), brief: '# Goal\n\nShip the parser.\n\n## Do\n\n1. Parse.\n2. Test.\n' };
  const { run, studio, home } = await fixture(t, { 'AGT-4744': entry });
  const printed = await run(['brief', 'AGT-4744'], { json: false });
  assert.equal(printed.code, 0, printed.stderr);
  assert.equal(printed.stdout, '# Goal\n\nShip the parser.\n\n## Do\n\n1. Parse.\n2. Test.\n');

  const file = path.join(home, 'brief.md');
  const next = `# Goal\n\nShip the parser and the printer.\n\n## Do\n\n1. Parse.\n2. Test.\n${'More detail. '.repeat(600)}\n`;
  fs.writeFileSync(file, next);
  const replaced = await run(['brief', 'AGT-4744', '--file', file], { json: false });
  assert.equal(replaced.code, 0, replaced.stderr);
  assert.match(replaced.stdout, /^Replaced the brief of AGT-4744: 2 lines added, 1 removed\.$/m);
  assert.match(replaced.stdout, /^- Ship the parser\.$/m);
  assert.match(replaced.stdout, /^\+ Ship the parser and the printer\.$/m);
  const write = studio.requests.find(request => request.method === 'PUT' && request.path === '/api/tasks/AGT-4744/files/prompt.md');
  assert.equal(write.body.content, next, 'the file content travels as the body, never as an argument');
  assert.match(write.ifMatch, /^"r\d+"$/);
  assert.equal(entry.brief, next);

  const same = await run(['brief', 'AGT-4744', '--file', file]);
  assert.equal(same.code, 0);
  assert.equal(same.data.changed, false);
});

test('brief --file is refused while a run is live, locally or remotely, and for an empty file', async t => {
  const remote = { card: card('AGT-4745', { state: '3-progress' }), brief: 'Old.\n', attempts: liveProjection('AGT-4745') };
  const local = { card: card('AGT-4746', { state: '3-progress' }), brief: 'Old.\n', liveRuns: 1 };
  const { run, studio, home } = await fixture(t, { 'AGT-4745': remote, 'AGT-4746': local });
  const file = path.join(home, 'brief.md');
  fs.writeFileSync(file, 'New.\n');
  const remoteRefusal = await run(['brief', 'AGT-4745', '--file', file]);
  assert.equal(remoteRefusal.code, 6);
  assert.equal(remoteRefusal.data.error, 'run-live');
  assert.ok(!studio.requests.some(request => request.method === 'PUT'), 'a remote live run is refused before the write');
  const localRefusal = await run(['brief', 'AGT-4746', '--file', file]);
  assert.equal(localRefusal.code, 6, 'Studio refuses the write while the local CLI runs');
  assert.equal(local.brief, 'Old.\n');
  fs.writeFileSync(file, '  \n');
  assert.equal((await run(['brief', 'AGT-4746', '--file', file])).code, 2);
});

test('delete needs --yes, refuses a started card, and prints what Studio deleted', async t => {
  const cards = {
    'AGT-4755': { card: card('AGT-4755', { state: '0-backlog', title: 'Duplicate of AGT-4745' }) },
    'AGT-4745': { card: card('AGT-4745', { state: '2-ready' }), attempts: pendingProjection },
    'AGT-4760': { card: card('AGT-4760', { state: '0-backlog' }), deleteRefusal: 'Hard deletion is limited to unstarted drafts. Evidence: results/status.md.' },
  };
  const { run, studio } = await fixture(t, cards);
  const unconfirmed = await run(['delete', 'AGT-4755']);
  assert.equal(unconfirmed.code, 2);
  assert.equal(unconfirmed.data.error, 'confirmation-required');

  const started = await run(['delete', 'AGT-4745', '--yes']);
  assert.equal(started.code, 6);
  assert.equal(started.data.error, 'card-started');
  const protectedCard = await run(['delete', 'AGT-4760', '--yes']);
  assert.equal(protectedCard.code, 6);
  assert.equal(protectedCard.data.error, 'card-delete-protected');
  assert.ok(!studio.requests.some(request => request.method === 'DELETE' && request.path === '/api/tasks/AGT-4745'));

  const deleted = await run(['delete', 'AGT-4755', '--yes', '--reason', 'Duplicate of AGT-4745'], { json: false });
  assert.equal(deleted.code, 0, deleted.stderr);
  assert.equal(deleted.stdout.trim(), 'Deleted AGT-4755 "Duplicate of AGT-4745" from 0-backlog of Demo App.');
  const request = studio.requests.find(item => item.method === 'DELETE' && item.path === '/api/tasks/AGT-4755');
  assert.deepEqual(request.query, { project: 'Demo App', reason: 'Duplicate of AGT-4745' });
  assert.match(request.ifMatch, /^"r\d+"$/);
  assert.equal(cards['AGT-4755'], undefined);
  assert.equal((await run(['card', 'AGT-4755'])).code, 5);
});

test('short-version reads and writes one card and travels with creation', async t => {
  const entry = { card: card('AGT-4782', { state: '2-ready' }) };
  const { run, studio } = await fixture(t, { 'AGT-4782': entry });
  const text = 'Find your receipts faster.';
  const set = await run(['short-version', 'AGT-4782', text]);
  assert.equal(set.code, 0, set.stderr);
  assert.equal((await run(['short-version', 'AGT-4782'])).data.shortVersion, text);
  entry.card.shortVersionGenerated = true;
  assert.equal((await run(['short-version', 'AGT-4782'])).data.shortVersionGenerated, true);
  const created = await run(['create', '--project', 'Demo App', '--title', 'Receipts', '--short-version', text]);
  assert.equal(created.code, 0, created.stderr);
  assert.equal(studio.requests.find(r => r.method === 'POST' && r.path === '/api/tasks/').body.shortVersion, text);
  assert.equal((await run(['short-version', 'AGT-4782', 'x'.repeat(281)])).code, 2);
  assert.equal((await run(['short-version', 'AGT-4782', 'One. Two. Three. Four.'])).code, 2);
});

test('summary sets the short summary; create --summary sends it; long or empty summaries are refused', async t => {
  const entry = { card: card('AGT-4782', { state: '2-ready' }) };
  const { run, studio } = await fixture(t, { 'AGT-4782': entry, 'AGT-4783': { card: card('AGT-4783', { state: '3-progress' }), liveRuns: 1 } });
  const set = await run(['summary', 'AGT-4782', 'Adds', 'park,', 'brief', 'and', 'delete', 'to', 'studio-op.']);
  assert.equal(set.code, 0, set.stderr);
  assert.equal(entry.card.summary, 'Adds park, brief and delete to studio-op.');
  const write = studio.requests.find(request => request.method === 'PUT' && request.path === '/api/tasks/AGT-4782/summary');
  assert.match(write.ifMatch, /^"r\d+"$/);
  const live = await run(['summary', 'AGT-4783', 'Text while running']);
  assert.equal(live.code, 6);
  assert.equal(live.data.error, 'task-running');

  const created = await run(['create', '--project', 'Demo App', '--title', 'Park cards', '--summary', 'Operator park for Ready cards.']);
  assert.equal(created.code, 0, created.stderr);
  assert.equal(studio.requests.find(request => request.method === 'POST' && request.path === '/api/tasks/').body.summary,
    'Operator park for Ready cards.');

  const before = studio.requests.length;
  for (const args of [['summary', 'AGT-4782'], ['summary', 'AGT-4782', 'x'.repeat(1001)], ['summary', 'AGT-4782', ' '],
    ['create', '--project', 'Demo App', '--title', 'Too long', '--summary', 'x'.repeat(1001)]])
    assert.equal((await run(args)).code, 2, args.join(' ').slice(0, 60));
  assert.equal(studio.requests.length, before);
});

test('briefDiff shows changed lines with one context line and caps long diffs', () => {
  const diff = briefDiff('a\nb\nc\nd\ne\n', 'a\nB\nc\nd\ne\nf\n');
  assert.equal(diff.added, 2);
  assert.equal(diff.removed, 1);
  assert.deepEqual(diff.lines, ['  a', '- b', '+ B', '  c', '...', '  e', '+ f']);
  const long = briefDiff('', Array.from({ length: 100 }, (_, index) => `line ${index}`).join('\n'));
  assert.equal(long.lines.length, 41);
  assert.match(long.lines.at(-1), /^\.\.\. \d+ more diff lines$/);
});

// The board Studio rejects writes without both lease and current revision (board-studio.mjs).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { Readable } from 'node:stream';
import { setTimeout as delay } from 'node:timers/promises';
import { COMMANDS } from '../src/cli.mjs';
import { boardStudio as fixture } from './board-studio.mjs';
import { reviewProjection } from './fake-studio.mjs';

for (const json of [true, false]) test(`working-set commands have ${json ? 'JSON' : 'compact text'} output and enforce each card fence`, async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'cards.json');
  fs.writeFileSync(file, JSON.stringify([
    { id: 'first', title: 'First', project: 'Demo', mode: 'coding', type: 'feature', level: 'high', cli: 'codex', model: 'demo-model', prompt: 'Implement one.',
      summary: '  Adds the parser.  ', shortVersion: ' Read notes more easily. ' },
    { id: 'second', title: 'Second', project: 'Demo', dependsOn: ['first'] },
  ]));
  const commands = [['snap'], ['card', 'DEMO-1', 'DEMO-3'], ['ready'], ['deps', 'ready'],
    ['continue', 'DEMO-4', f.prompt, 'high', 'codex', 'demo-model'], ['move', 'humanReview', 'DEMO-1', 'DEMO-2'],
    ['top', 'DEMO-1', 'DEMO-2', '--force'], ['route', 'codex', 'new-model', 'low', 'DEMO-1', '--project', 'Demo', '--host', 'coding-runner', '--dry-run'],
    ['depends', 'DEMO-1', 'DEMO-3'], ['accept', 'DEMO-3'], ['accept-with-reason', 'DEMO-4', 'A code-free delivery accepted by the authorized owner.'],
    ['create', file], ['quota'], ['why', 'DEMO-1'], ['get', '/api/echo'], ['post', '/api/echo', '{"value":1}'],
    ['put', '/api/echo', '{"value":2}'], ['put', '/api/tasks/DEMO-1/model?project=Demo', '{"model":"raw-model"}'],
    ['post', '/api/tasks/DEMO-1/move?project=Demo', '{"targetState":"2-ready"}']];
  for (const args of commands) {
    const output = await f.run(args, { json });
    assert.equal(output.code, 0, `${args[0]}: ${output.stdout}${output.stderr}`);
    assert.ok(json ? output.data.ok : output.stdout.trim().length > 0, `${args[0]} has output`);
    if (!json && args[0] === 'card') assert.match(output.stdout, /integration=integrated/);
  }
  assert.ok(f.requests.every(req => req.auth === `Bearer ${f.token}`));
  const scopedRoute = f.requests.find(req => req.route.endsWith('/route-change/requests'));
  // AGT-4746: --dry-run --host keeps the scoped route request preview; its pin is the operator's hard pin.
  assert.deepEqual(scopedRoute.body, { kind: 'card', target: 'DEMO-1', cli: 'codex', model: 'new-model',
    thinking: 'low', pin: 'hard', host: 'coding-runner' });
  assert.equal(f.cards.get('DEMO-1').thinkingLevel, 'high', 'preview does not edit the current route');
  const continued = f.requests.find(req => req.route.endsWith('/continue'));
  assert.deepEqual(continued.body, { prompt: 'Fix the parser.\n', mode: 'continue', model: 'demo-model', cliType: 'codex', thinkingLevel: 'high' });
  const create = f.requests.filter(req => req.route === '/api/tasks/' && req.method === 'POST');
  assert.ok(create.every(req => req.body.targetState === '0-backlog' && req.body.watchPath === '/resolved/demo'));
  assert.equal(create[0].body.mode, 'coding'); assert.equal(create[0].body.thinkingLevel, 'high');
  assert.equal(create[0].body.model, 'demo-model'); assert.equal(create[0].body.promptMarkdown, 'Implement one.');
  // AGT-4782: a bulk card's summary travels with the create; a card without one sends none.
  assert.equal(create[0].body.shortVersion, 'Read notes more easily.');
  assert.equal(create[0].body.summary, 'Adds the parser.'); assert.equal(create[1].body.summary, undefined);
  const edges = f.requests.find(req => req.route === '/api/tasks/DEMO-7/references');
  assert.deepEqual(edges.body.dependsOn, ['DEMO-6']);
  const lastReferences = f.requests.findLastIndex(req => /DEMO-[67]\/references$/.test(req.route));
  const firstPromotion = f.requests.findIndex(req => /DEMO-[67]\/move$/.test(req.route));
  assert.ok(lastReferences < firstPromotion, 'all dependencies precede the first Ready move');
  assert.deepEqual([...f.cards.values()].filter(card => card.state === '2-ready').sort((a, b) => a.order - b.order).slice(0, 2).map(card => card.key), ['DEMO-6', 'DEMO-7']);
  const referenceWrite = f.requests.find(req => req.route === '/api/tasks/DEMO-1/references');
  assert.deepEqual(referenceWrite.body.relatedTo, ['DEMO-3'], 'depends preserves other relations');
  const writes = f.requests.filter(req => req.method !== 'GET' && /^\/api\/tasks\/[^/]+\//.test(req.route) && !req.route.endsWith('/attention'));
  for (const write of writes) assert.match(write.ifMatch, /^"\d+"$/, `${write.route} has the attention revision`);
});

// AGT-4746: routing set-step applies directly; a scoped card route request is still previewed
// with route --dry-run --host and redeemed with routing apply.
test('a scoped route request previews one card and redeems the same exact approval request', async t => {
  const f = await fixture(t);
  const preview = await f.run(['route', 'codex', 'gpt-6-sol', 'medium', 'DEMO-1', '--dry-run', '--host', 'coding-runner', '--project', 'Demo']);
  assert.equal(preview.code, 0, preview.stderr);
  const apply = ['routing', 'apply', 'preview-1', '--project', 'Demo'];
  assert.equal((await f.run([...apply, '--force'])).code, 2);
  assert.notEqual((await f.run(apply)).code, 0);
  assert.equal((await f.run([...apply, '--approval', 'approval-1'])).code, 0);
  const writes = f.requests.filter(req => req.method === 'POST' && req.route.endsWith('/apply'));
  assert.equal(writes.length, 2);
  assert.deepEqual(writes[0].body, writes[1].body);
  assert.deepEqual(writes[1].body, { digest: 'frozen-request-digest', target: 'DEMO-1',
    route: { cli: 'codex', model: 'gpt-6-sol', thinking: 'medium', pin: 'hard' }, reviewAttemptId: null });
  assert.equal(writes[1].approval, 'approval-1');
  assert.ok(!f.requests.some(req => req.method === 'PUT' && req.route.endsWith('/route')), 'the preview writes no card route');
});

for (const json of [false, true]) test(`card, deps, move and accept print resolved Studio links in ${json ? 'JSON' : 'text'}`, async t => {
  const f = await fixture(t);
  const link = key => `${f.url}/#/tasks/${key}`;
  const card = await f.run(['card', 'one', '--project', 'Demo'], { json });
  const deps = await f.run(['deps', 'ready'], { json });
  const moved = await f.run(['move', 'humanReview', 'one', 'DEMO-2', '--project', 'Demo'], { json });
  const accepted = await f.run(['accept', 'three', '--project', 'Demo'], { json });
  for (const output of [card, deps, moved, accepted]) assert.equal(output.code, 0, output.stderr);
  if (json) {
    assert.equal(card.data.cards[0].link, link('DEMO-1'));
    assert.equal(deps.data.edges.find(edge => edge.key === 'DEMO-1').link, link('DEMO-1'));
    assert.deepEqual(moved.data.items.map(item => item.answer.link), [link('DEMO-1'), link('DEMO-2')]);
    assert.equal(accepted.data.link, link('DEMO-3'));
  } else {
    assert.ok(card.stdout.trimEnd().endsWith(` link=${link('DEMO-1')}`));
    assert.ok(deps.stdout.split('\n').includes(`DEMO-1 -> DEMO-2 3-progress ${link('DEMO-1')}`));
    assert.deepEqual(moved.stdout.trimEnd().split('\n'), [`one done ${link('DEMO-1')}`, `DEMO-2 done ${link('DEMO-2')}`]);
    assert.ok(accepted.stdout.trimEnd().endsWith(`. ${link('DEMO-3')}`));
  }
});

test('snap renders lane counts, running CLI, dated escalation first line, accept verdict, slots, pending work and batches', async t => {
  const f = await fixture(t);
  const value = await f.run(['snap']);
  assert.equal(value.data.counts['2-ready'], 2);
  assert.equal(value.data.counts['7-archive'], 12);
  assert.equal(value.data.progress[0].cli, 'claude');
  assert.equal(value.data.progress[0].link, `${f.url}/#/tasks/DEMO-2`);
  assert.deepEqual(value.data.escalated[0], { key: 'DEMO-4', date: '2026-11-25T10:00:00Z', reason: 'Need clarification.',
    link: `${f.url}/#/tasks/DEMO-4` });
  assert.equal(value.data.acceptedReview[0].link, `${f.url}/#/tasks/DEMO-3`);
  const plain = await f.run(['snap'], { json: false });
  assert.equal(plain.code, 0, plain.stderr);
  assert.deepEqual(plain.stdout.split('\n').slice(1, 4), [
    `running DEMO-2 claude ${f.url}/#/tasks/DEMO-2`,
    `escalated DEMO-4 2026-11-25T10:00:00Z ${f.url}/#/tasks/DEMO-4 Need clarification.`,
    `accept DEMO-3 ${f.url}/#/tasks/DEMO-3`,
  ]);
  assert.deepEqual(value.data.gates[0].slots, { busy: 1, total: 2 });
  assert.equal(value.data.gates[0].pending.length, 1); assert.equal(value.data.batches[0].batchId, 'batch-1');
  assert.deepEqual((await f.run(['quota'])).data.subscriptions[0], { cliType: 'codex', subscriptionKey: 'subscription-1', window: 'weekly', usedPercent: 64, resetAt: '2026-11-28T00:00:00Z', status: 'fresh' });
  assert.deepEqual((await f.run(['ready'])).data.cards.map(card => card.key), ['DEMO-5', 'DEMO-1']);
  assert.deepEqual((await f.run(['deps', 'ready'])).data.edges.map(edge => edge.predecessorLane), ['5-human-review', '3-progress']);
});

test('snap reads 20 gates and 12 escalations within ten seconds with a shared six-request limit', async t => {
  const projectNames = Array.from({ length: 20 }, (_, index) => `Project ${index + 1}`);
  const keys = Array.from({ length: 12 }, (_, index) => `DEMO-${index + 1}`);
  const date = '2026-12-09T22:25:00Z';
  const fullReason = 'The operator needs the complete explanation. '.repeat(4).trimEnd();
  const gates = projectNames.map((project, index) => ({ project, slots: { busy: index, total: 20 }, pending: [] }));
  const configuredOrigin = 'https://studio.example.com';
  const escalated = keys.map(key => ({ key, date, reason: `${key}: ${fullReason}`, link: `${configuredOrigin}/#/tasks/${key}` }));
  const batch = { batchId: 'batch-1', phase: 'review' };
  const routes = new Map([
    ['/api/tasks/grouped', [2500, { '5e-escalated': keys.map(key => ({
      key, projectName: projectNames[0], parkedBlocker: { reason: fullReason.slice(0, 100) },
    })) }]],
    ['/api/operator/batch-triage', [1000, { projects: [{ project: projectNames[0], flights: [batch] }] }]],
    ['/api/watch-paths', [500, projectNames.map(name => ({ name }))]],
    ['/api/tasks/archive', [500, { total: 42 }]],
    ...gates.map(gate => [`/api/projects/${encodeURIComponent(gate.project)}/batch-gate/state`,
      [1000, { gateSlots: gate.slots, pending: gate.pending }]]),
    ...escalated.map(({ key, reason }) => [`/api/tasks/${key}`,
      [1200, { info: { key, parkedBlocker: { parkedAt: date, reason: `${reason}\nMore detail.` } } }]]),
  ]);
  const requested = [];
  let boardFinished = false;
  let gatesFinished = 0;
  let gateStartedBeforeBoardFinished = false;
  let detailStartedBeforeGatesFinished = false;
  let active = 0;
  let peak = 0;
  const client = {
    async send(method, route, { query } = {}) {
      assert.equal(method, 'GET');
      assert.ok(routes.has(route), `Unexpected route ${route}`);
      if (route.startsWith('/api/tasks/DEMO-')) {
        assert.deepEqual(query, { project: projectNames[0] });
        detailStartedBeforeGatesFinished ||= gatesFinished < gates.length;
      }
      const isGate = route.endsWith('/batch-gate/state');
      gateStartedBeforeBoardFinished ||= isGate && !boardFinished;
      if (route === '/api/tasks/archive') assert.deepEqual(query, { limit: 1 });
      requested.push(route);
      peak = Math.max(peak, ++active);
      const [milliseconds, body] = routes.get(route);
      await delay(milliseconds);
      if (route === '/api/tasks/grouped') boardFinished = true;
      if (isGate) gatesFinished++;
      active--;
      return { status: 200, body };
    },
    async request(...args) {
      return (await this.send(...args)).body;
    },
  };
  const start = performance.now();
  const value = await COMMANDS.snap.run({ client, configuredOrigin }, [], {});
  const elapsed = performance.now() - start;
  t.diagnostic(`snap fixture: ${elapsed.toFixed(0)} ms, peak ${peak} requests`);

  const counts = {
    '0-backlog': 0, '1-preparation': 0, '1a-orchestrator-prep': 0, '2-ready': 0, '3-progress': 0,
    '3a-failed-pickup': 0, '3b-code-not-complete': 0, '4-auto-review': 0, '5-human-review': 0,
    '5e-escalated': 12, '6-completed': 0, '7-archive': 42,
  };
  assert.deepEqual(value.data, { counts, progress: [], escalated, acceptedReview: [], gates,
    batches: [{ project: projectNames[0], ...batch }] });
  assert.equal(value.text, [
    Object.entries(counts).map(([lane, count]) => `${lane}=${count}`).join(' '),
    ...escalated.map(card => `escalated ${card.key} ${card.date} ${card.link} ${card.reason}`),
    ...gates.map(gate => `gate ${gate.project} slots=${JSON.stringify(gate.slots)} pending=0`),
    `batch ${projectNames[0]} batch-1 review`,
  ].join('\n'));
  assert.deepEqual(requested.toSorted(), [...routes.keys()].toSorted());
  assert.ok(peak <= 6, `Expected at most 6 requests in flight, saw ${peak}`);
  assert.ok(elapsed <= 10_000, `Expected snap within 10 seconds, took ${elapsed.toFixed(0)} ms`);
  assert.ok(gateStartedBeforeBoardFinished, 'Gate reads start as soon as the watch paths arrive');
  assert.ok(detailStartedBeforeGatesFinished, 'Escalation details start while gate reads are in flight');
});

test('snap --timing reports each HTTP request on stderr and preserves JSON output', async t => {
  const f = await fixture(t);
  const normal = await f.run(['snap']);
  assert.equal(normal.code, 0);
  assert.equal(normal.stderr, '');

  const firstTimedRequest = f.requests.length;
  f.state.warming = 1;
  const timed = await f.run(['snap', '--timing']);
  assert.equal(timed.code, 0);
  assert.equal(timed.stdout, normal.stdout);
  const requests = f.requests.slice(firstTimedRequest);
  assert.equal(requests.filter(({ route }) => route === '/api/tasks/DEMO-4').length, 2, 'detail was retried');
  const timings = timed.stderr.trimEnd().split('\n').map(line => {
    const timing = /^snap timing (GET \/\S+) \d+ ms$/.exec(line);
    assert.ok(timing, line);
    return timing[1];
  });
  assert.deepEqual(timings.toSorted(), requests.map(({ method, route }) => `${method} ${route}`).toSorted());
});

test('why reports all published blocks and project slot exhaustion, and admits unknown scheduling causes', async t => {
  const f = await fixture(t);
  const blocked = await f.run(['why', 'DEMO-1']);
  assert.deepEqual(blocked.data.reasons.map(reason => reason.class), ['dependency', 'dispatch-rule', 'quota', 'slot']);
  f.state.blocked = false;
  assert.equal((await f.run(['why', 'DEMO-1'])).data.reasons[0].class, 'unexplained');
  assert.equal((await f.run(['why', 'DEMO-5'])).data.reasons[0].class, 'unknown');
  assert.equal((await f.run(['why', 'DEMO-2'])).data.lane, '3-progress');
});

test('why names the review host placement of a card in Auto Review', async t => {
  const f = await fixture(t);
  f.cards.set('DEMO-6', { key: 'DEMO-6', id: 'six', projectName: 'Demo', state: '4-auto-review', references: { dependsOn: [] } });
  assert.equal((await f.run(['why', 'DEMO-6'])).data.reasons[0].class, 'unexplained');
  f.state.reviewPlacement = true;
  const held = await f.run(['why', 'DEMO-6']);
  assert.equal(held.data.lane, '4-auto-review');
  assert.deepEqual(held.data.reasons.map(reason => [reason.class, reason.code]), [['review-host', 'review-host-other-hosts-loaded']]);
  assert.equal(held.data.reasons[0].codingHost, 'kori');
  const text = await f.run(['why', 'DEMO-6'], { json: false });
  assert.ok(text.stdout.includes('DEMO-6 review-host: review-host-other-hosts-loaded: Every other review host'));
});

test('why names the start memory of the machine for a waiting review only, once per machine', async t => {
  const f = await fixture(t);
  f.state.startMemoryHold = 'kori-docker: 5 runs started in the last 10 minutes reserve 30.0 GiB; next check at 04:13:05Z';
  const card = { key: 'DEMO-6', state: '4-auto-review', projectName: 'Demo' };
  f.cards.set('DEMO-6', card);
  const held = await f.run(['why', 'DEMO-6'], { json: false });
  assert.equal(held.stdout, `DEMO-6 admission: host-start-memory: ${f.state.startMemoryHold}\n`);
  card.liveStatus = { queue: { kind: 'review', state: 'reviewing', executorId: 'kori-review', since: new Date().toISOString() } };
  assert.doesNotMatch((await f.run(['why', 'DEMO-6'], { json: false })).stdout, /host-start-memory/);
});

test('why names a running review and flags it after 60 minutes', async t => {
  const f = await fixture(t);
  const since = new Date(Date.now() - 61 * 60_000).toISOString();
  const queue = { kind: 'review', state: 'reviewing', executorId: 'runner-review', since };
  f.cards.set('DEMO-6', { key: 'DEMO-6', state: '4-auto-review', projectName: 'Demo', liveStatus: { queue } });
  const value = await f.run(['why', 'DEMO-6'], { json: false });
  assert.equal(value.code, 0, value.stderr);
  assert.ok(value.stdout.includes(`DEMO-6 review: reviewing on runner-review since ${since} (over 60 minutes)`));
  queue.since = new Date(Date.now() - 59 * 60_000).toISOString();
  assert.doesNotMatch((await f.run(['why', 'DEMO-6'], { json: false })).stdout, /over 60 minutes/);
});

test('why shows integration position, one-line merge failure, and waiting or integrating state', async t => {
  const f = await fixture(t);
  const queue = { kind: 'review', state: 'integration',
    reason: 'integration queue position 2 of 4; in front: one; previous attempt failed: Checkout failed.\nFile locked.' };
  f.cards.set('DEMO-6', { key: 'DEMO-6', state: '4-auto-review', projectName: 'Demo', liveStatus: { queue } });
  const value = await f.run(['why', 'DEMO-6'], { json: false });
  assert.equal(value.code, 0, value.stderr);
  assert.match(value.stdout, /DEMO-6 integration: integration queue position 2 of 4/);
  assert.match(value.stdout, /DEMO-6 last merge failure: Checkout failed\. File locked\.\n/);
  for (const reason of ['waiting for delivery integration', 'integration queue position 1 of 4; integrating now']) {
    queue.reason = reason;
    assert.ok((await f.run(['why', 'DEMO-6'], { json: false })).stdout.includes(reason));
  }
});

test('why links the conflict owner and reads its current lane', async t => {
  const f = await fixture(t);
  const queue = { kind: 'review', state: 'integration', reasonCode: 'integration-conflict-hold',
    reason: 'held by the conflict recovery of DEMO-2 for one.cs since 2026-11-27 08:00:00 UTC. Released when DEMO-2 lands or leaves Ready, Progress and Auto Review.' };
  f.cards.set('DEMO-6', { key: 'DEMO-6', state: '4-auto-review', projectName: 'Demo', liveStatus: { queue } });
  const value = await f.run(['why', 'DEMO-6'], { json: false });
  assert.equal(value.code, 0, value.stderr);
  assert.ok(value.stdout.includes(`DEMO-6 integration conflict: DEMO-2 (3-progress) ${f.url}/#/tasks/DEMO-2`));
  assert.ok(value.stdout.includes(queue.reason));

  f.cards.delete('DEMO-2');
  const missing = await f.run(['why', 'DEMO-6']);
  const conflict = missing.data.reasons.find(reason => reason.class === 'integration conflict');
  assert.equal(conflict.owner, 'DEMO-2');
  assert.equal(conflict.link, null);
});

test('reoffer clears the published rejection with attention and revision, including cards without a rejection', async t => {
  const f = await fixture(t);
  const card = f.cards.get('DEMO-1');
  card.executionLocation = { lastRejection: { code: 'disk-pressure', reason: 'Disk pressure on the run host.' } };
  const value = await f.run(['reoffer', 'DEMO-1', 'DEMO-5', '--project', 'Demo'], { json: false });
  assert.equal(value.code, 0, value.stderr);
  assert.equal(value.stdout, 'DEMO-1 cleared: Disk pressure on the run host.\nDEMO-5 no rejection\n');
  assert.equal(card.executionLocation.lastRejection, null);
  assert.deepEqual(f.requests.filter(req => req.method === 'DELETE').map(req => [req.route, req.query, req.ifMatch]), [
    ['/api/tasks/DEMO-1/dispatch-rejection', '?project=Demo', '"1"'],
    ['/api/tasks/DEMO-5/dispatch-rejection', '?project=Demo', '"1"'],
  ]);
});

test('reoffer reports completed cards and keeps the rejection when the next write is stale', async t => {
  const f = await fixture(t);
  const card = f.cards.get('DEMO-5');
  card.executionLocation = { lastRejection: { reason: 'Disk pressure.' } };
  f.state.stale = 'DEMO-5';
  const value = await f.run(['reoffer', 'DEMO-1', 'DEMO-5']);
  assert.equal(value.code, 6);
  assert.equal(value.data.answer.failedCard, 'DEMO-5');
  assert.deepEqual(value.data.answer.completed, [{ key: 'DEMO-1', answer: { reason: null } }]);
  assert.equal(card.executionLocation.lastRejection.reason, 'Disk pressure.');
  assert.equal(f.requests.filter(req => req.method === 'DELETE').length, 2);
});

test('reoffer refuses to confirm a clear when the same rejection remains visible', async t => {
  const f = await fixture(t);
  f.cards.get('DEMO-1').executionLocation = { lastRejection: { reason: 'Disk pressure.' } };
  f.state.ignoreClear = true;
  const value = await f.run(['reoffer', 'DEMO-1']);
  assert.equal(value.code, 1);
  assert.equal(value.data.error, 'reoffer-not-applied');
  assert.match(value.stderr, /still shows the same dispatch rejection/);
  assert.deepEqual(value.data.completed, []);
});

test('server refusal preserves the full text on stderr and exits with the conflict code, including JSON mode', async t => {
  const f = await fixture(t);
  f.state.refuse = 'DEMO-3';
  for (const json of [true, false]) {
    const output = await f.run(['accept', 'DEMO-3'], { json });
    assert.equal(output.code, 6);
    assert.ok(output.stderr.includes(f.refusal));
    assert.equal(f.cards.get('DEMO-3').state, '5-human-review');
  }
  f.state.refuse = 'DEMO-4';
  assert.equal((await f.run(['accept-with-reason', 'DEMO-4', 'An explicit owner reason for completion.'])).code, 6);
});

// AGT-4734: the board commands use the one exit code table; a 404 no longer exits 3 like a credential refusal.
test('not found is 5; attention-held and stale revisions are 6 and never blindly retry', async t => {
  const f = await fixture(t);
  assert.equal((await f.run(['card', 'MISSING'])).code, 5);
  assert.equal((await f.run(['move', 'ready', 'MISSING'])).code, 5);
  f.state.refuse = 'attention';
  const held = await f.run(['put', '/api/tasks/DEMO-1/cli-type', '{"cliType":"codex"}']);
  assert.equal(held.code, 6); assert.match(held.stderr, /attention-held/);
  assert.ok(!f.requests.some(req => req.route.endsWith('/cli-type')));
  f.state.refuse = null; f.state.stale = true;
  const stale = await f.run(['put', '/api/tasks/DEMO-1/model', '{"model":"new"}']);
  assert.equal(stale.code, 6); assert.match(stale.stderr, /stale-card-revision/);
  assert.equal(f.requests.filter(req => req.route.endsWith('/model')).length, 1);
});

const readyKeys = f => [...f.cards.values()].filter(card => card.state === '2-ready').sort((a, b) => (a.order ?? 999) - (b.order ?? 999)).map(card => card.key);

test('top reorders cards already in Ready through the lane reorder and reads the order back', async t => {
  const f = await fixture(t);
  assert.deepEqual(readyKeys(f), ['DEMO-5', 'DEMO-1']);
  const value = await f.run(['top', 'DEMO-1']);
  assert.equal(value.code, 0, value.stderr);
  assert.deepEqual(readyKeys(f), ['DEMO-1', 'DEMO-5']);
  assert.ok(!f.requests.some(req => req.route.endsWith('/move')), 'a card in Ready is not moved');
  const reorder = f.requests.find(req => req.route === '/api/tasks/reorder');
  assert.deepEqual(reorder.body.jobs, [{ jobId: 'one', watchPath: '/resolved/demo' }, { jobId: 'five', watchPath: '/resolved/demo' }]);
  assert.deepEqual(value.data.positions, [{ key: 'DEMO-1', project: 'Demo', position: 1, of: 2 }]);
  assert.match((await f.run(['ready'], { json: false })).stdout, /^1 DEMO-1 Demo test-model high\n2 DEMO-5 Demo other-model low/);
  const reads = f.requests.length;
  assert.equal((await f.run(['top', 'DEMO-1'])).code, 0);
  assert.ok(!f.requests.slice(reads).some(req => req.method === 'POST'), 'a card already first is left alone');
});

test('top with several keys leaves them first in the given order across lanes', async t => {
  const f = await fixture(t);
  f.cards.get('DEMO-4').state = '0-backlog';
  const value = await f.run(['top', 'DEMO-5', 'DEMO-4', 'DEMO-1'], { json: false });
  assert.equal(value.code, 0, value.stderr);
  assert.deepEqual(readyKeys(f), ['DEMO-5', 'DEMO-4', 'DEMO-1']);
  const moves = f.requests.filter(req => req.route.endsWith('/move'));
  assert.deepEqual(moves.map(req => [req.route, req.body]), [
    ['/api/tasks/DEMO-4/move', { targetState: '2-ready', targetIndex: 0, expectedSourceState: '0-backlog' }],
  ]);
  assert.match(value.stdout, /DEMO-5 1 in Ready of Demo\nDEMO-4 2 in Ready of Demo\nDEMO-1 3 in Ready of Demo/);
  assert.equal((await f.run(['top', 'DEMO-1', 'DEMO-1'])).code, 2);
});

test('top refuses Progress and leased or completion-pending Ready cards before writing', async t => {
  const f = await fixture(t);
  f.cards.get('DEMO-4').state = '0-backlog';
  const run = { attemptId: 'run-1', state: 'leased', lease: { expiresAt: new Date(Date.now() + 60_000).toISOString() } };
  f.state.runs.set('DEMO-1', run);
  for (const [key, reason] of [['DEMO-2', /3-progress/], ['DEMO-1', /live run lease .*run-1/]]) {
    const value = await f.run(['top', 'DEMO-4', key]);
    assert.equal(value.code, 6);
    assert.match(value.stderr, reason);
  }
  run.lease.expiresAt = new Date(Date.now() - 60_000).toISOString();
  run.completionPending = true;
  const pending = await f.run(['top', 'DEMO-4', 'DEMO-1']);
  assert.equal(pending.code, 6);
  assert.match(pending.stderr, /pending completion .*run-1/);
  assert.ok(!f.requests.some(req => req.method === 'POST'));
  run.completionPending = false;
  assert.equal((await f.run(['top', 'DEMO-1'])).code, 0);
});

test('top refuses a Backlog card that changes lane before the move', async t => {
  const f = await fixture(t);
  f.cards.get('DEMO-4').state = '0-backlog';
  f.state.claimOnAttention = 'DEMO-4';
  const value = await f.run(['top', 'DEMO-4']);
  assert.equal(value.code, 6);
  assert.match(value.stderr, /lane-changed/);
  assert.equal(f.cards.get('DEMO-4').state, '3-progress');
  assert.ok(!f.requests.some(req => req.route === '/api/tasks/reorder'));
});

test('top fails with the actual positions when the read-back differs', async t => {
  const f = await fixture(t);
  f.state.ignoreReorder = true;
  for (const json of [true, false]) {
    const value = await f.run(['top', 'DEMO-1'], { json });
    assert.equal(value.code, 1);
    assert.match(value.stderr, /Ready of Demo does not start with DEMO-1: DEMO-1 at 2 of 2\./);
  }
  assert.deepEqual(readyKeys(f), ['DEMO-5', 'DEMO-1']);
});

test('top preserves requested order; bulk acceptance and moves report completed items on partial failure', async t => {
  const f = await fixture(t);
  f.state.runs.set('DEMO-1', { attemptId: 'run-1', state: 'leased', completionPending: true });
  const forced = await f.run(['top', 'DEMO-2', 'DEMO-1', 'DEMO-5', '--force']);
  assert.equal(forced.code, 0, forced.stderr);
  assert.ok(!f.requests.some(req => req.route.startsWith('/api/attempts/tasks/')));
  assert.deepEqual(readyKeys(f), ['DEMO-2', 'DEMO-1', 'DEMO-5']);
  const moved = await f.run(['move', 'humanReview', 'DEMO-2', 'MISSING', 'DEMO-1']);
  assert.equal(moved.code, 5); assert.equal(moved.data.answer.completed[0].key, 'DEMO-2');
  assert.equal(moved.data.answer.completed[0].answer.link, `${f.url}/#/tasks/DEMO-2`);
  f.cards.get('DEMO-2').reviewProjection = reviewProjection();
  const accepted = await f.run(['accept', 'DEMO-2', 'DEMO-3']);
  assert.equal(accepted.code, 0); assert.equal(accepted.data.items.length, 2);
  assert.deepEqual(accepted.data.items.map(item => item.answer.link),
    [`${f.url}/#/tasks/DEMO-2`, `${f.url}/#/tasks/DEMO-3`]);
});

test('accept --batch submits the override batch with or without a card key (AGT-4801)', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'items.json');
  fs.writeFileSync(file, JSON.stringify([{ card: 'DEMO-4', project: 'Demo', reason: 'All review commands passed.',
    reservation: 'The review projection shows no attempt.' }]));
  for (const keys of [[], ['DEMO-4']]) {
    f.requests.length = 0;
    const output = await f.run(['accept', ...keys, '--batch', file, '--source', 'owner-chat']);
    assert.equal(output.code, 0, output.stderr);
    assert.equal(output.data.state, 'executed');
    const posts = f.requests.filter(req => req.route === '/api/auth/operator-session/batches');
    assert.equal(posts.length, 1);
    assert.equal(posts[0].body.class, 'cards.accept-override');
    assert.equal(posts[0].body.instructionSource, 'owner-chat');
    assert.deepEqual(posts[0].body.items.map(item => [item.card, item.targetLane]), [['DEMO-4', '6-completed']]);
    // The batch never takes the per-card acceptance path.
    assert.ok(!f.requests.some(req => req.route.startsWith('/api/tasks/')));
  }
  assert.equal((await f.run(['accept'])).code, 2);
});

test('bulk create validates local references and cycles before any writes and reports partial create keys', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'invalid.json');
  for (const cards of [
    [{ id: 'a', title: 'A', project: 'Demo', dependsOn: ['missing'] }],
    [{ id: 'a', title: 'A', project: 'Demo', dependsOn: ['a'] }],
    [{ id: 'a', title: 'A', project: 'Demo' }, { id: 'a', title: 'B', project: 'Demo' }],
    // AGT-4782: a summary over 1,000 characters, or not a string, is refused before any write.
    [{ id: 'a', title: 'A', project: 'Demo', summary: 'x'.repeat(1001) }],
    [{ id: 'a', title: 'A', project: 'Demo', summary: 42 }],
  ]) {
    fs.writeFileSync(file, JSON.stringify(cards));
    assert.equal((await f.run(['create', file])).code, 2);
  }
  assert.equal(f.requests.length, 0);
  fs.writeFileSync(file, JSON.stringify([{ id: 'a', title: 'A', project: 'Demo' }]));
  f.state.refuse = 'attention';
  const partial = await f.run(['create', file]);
  assert.equal(partial.code, 6); assert.equal(partial.data.answer.created[0].key, 'DEMO-6');
  assert.equal(f.cards.get('DEMO-6').state, '0-backlog');
});

// AGT-5319: the summary is stored with the create, so the brief check reads it on the Ready move;
// a card without one works as before; an unknown field refuses the whole file and names the field.
test('bulk create stores each summary before the brief check and refuses unknown fields', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'summary.json');
  fs.writeFileSync(file, JSON.stringify([{ id: 'a', title: 'A', project: 'Demo', summary: 'Adds the parser.' },
    { id: 'b', title: 'B', project: 'Demo', summary: 'Adds the reader.', brief: 'x', owner: 'y' }]));
  const refused = await f.run(['create', file]);
  assert.equal(refused.code, 2);
  assert.match(refused.stdout + refused.stderr, /unknown-field/);
  assert.match(refused.stdout + refused.stderr, /brief, owner/);
  assert.equal(f.requests.length, 0, 'no card is created');
  fs.writeFileSync(file, JSON.stringify([{ id: 'a', title: 'A', project: 'Demo', summary: 'Adds the parser.' },
    { id: 'b', title: 'B', project: 'Demo' }]));
  const output = await f.run(['create', file]);
  assert.equal(output.code, 0, output.stdout + output.stderr);
  assert.deepEqual([...f.state.briefChecks].sort((x, y) => x.key.localeCompare(y.key)), [{ key: 'DEMO-6', summary: 'Adds the parser.' }, { key: 'DEMO-7', summary: undefined }]);
  assert.equal(f.requests.filter(req => req.route.endsWith('/summary')).length, 0, 'no second summary call');
});

for (const createAnswer of ['id-only', 'keyed']) test(`bulk create with a ${createAnswer} create answer ends with keyed cards, edges and file order in Ready`, async t => {
  const f = await fixture(t);
  f.state.createAnswer = createAnswer;
  f.state.warming = createAnswer === 'id-only' ? 1 : 0;
  const file = path.join(f.home, 'pair.json');
  fs.writeFileSync(file, JSON.stringify([
    { id: 'parser', title: 'Parser', project: 'Demo', type: 'feature', level: 'high', cli: 'claude', model: 'demo-model' },
    { id: 'consumer', title: 'Consumer', project: 'Demo', dependsOn: ['parser'] },
  ]));
  const output = await f.run(['create', file]);
  assert.equal(output.code, 0, output.stdout + output.stderr);
  assert.deepEqual(output.data.cards.map(card => [card.localId, card.key]), [['parser', 'DEMO-6'], ['consumer', 'DEMO-7']]);
  assert.deepEqual(f.cards.get('DEMO-7').references.dependsOn, ['DEMO-6']);
  const ready = [...f.cards.values()].filter(card => card.state === '2-ready').sort((a, b) => a.order - b.order).map(card => card.key);
  assert.deepEqual(ready.slice(0, 2), ['DEMO-6', 'DEMO-7']);
  const parser = f.cards.get('DEMO-6');
  assert.deepEqual([parser.cliType, parser.model, parser.thinkingLevel], ['claude', 'demo-model', 'high']);
  const created = f.requests.find(req => req.route === '/api/tasks/' && req.method === 'POST');
  assert.equal(created.body.taskType, 'feature');
  const writes = f.requests.filter(req => req.method !== 'GET' && /^\/api\/tasks\/[^/]+\//.test(req.route));
  assert.ok(writes.every(req => /\/api\/tasks\/DEMO-[67]\//.test(req.route)), 'every follow-up write addresses the stable key');
  assert.equal(f.requests.some(req => req.method === 'GET' && req.route === '/api/tasks/created-5'), createAnswer === 'id-only');
  const single = await f.run(['create', '--project', 'Demo', '--title', 'Single'], { json: false });
  assert.equal(single.code, 0, single.stderr);
  assert.match(single.stdout, /^Created DEMO-8 in 0-backlog of Demo\./);
});

// A changed or incomplete create answer: neither the key, nor an id to read the card detail by.
// The card exists (Studio stored it), but studio-op cannot name it, so it refuses cleanly instead
// of crashing on a missing field.
test('a create answer with neither key nor id refuses cleanly instead of crashing', async t => {
  const f = await fixture(t);
  f.state.createAnswer = 'malformed';
  const output = await f.run(['create', '--project', 'Demo', '--title', 'Single']);
  assert.equal(output.code, 1, output.stdout + output.stderr);
  assert.equal(output.data.error, 'created-key-missing');
  assert.match(output.data.message, /Single.*stable key could not be read/);
});

test('bulk create sends each explicit web access choice and leaves the default to Studio', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'research.json');
  fs.writeFileSync(file, JSON.stringify([
    { title: 'Local research', project: 'Demo', mode: 'research', allowWebAccess: false },
    { title: 'Online research', project: 'Demo', mode: 'research', allowWebAccess: true },
    { title: 'Default research', project: 'Demo', mode: 'research' },
  ]));
  const output = await f.run(['create', file]);
  assert.equal(output.code, 0, output.stdout + output.stderr);
  const posts = f.requests.filter(req => req.method === 'POST' && req.route === '/api/tasks/');
  assert.deepEqual(posts.map(req => req.body.allowWebAccess), [false, true, undefined]);
});

test('single create sends an explicit web access choice and leaves the default to Studio', async t => {
  const f = await fixture(t);
  for (const value of [false, true, undefined]) {
    const args = ['create', '--project', 'Demo', '--title', 'Research', '--mode', 'research'];
    if (value !== undefined) args.push('--allow-web-access', String(value));
    const output = await f.run(args);
    assert.equal(output.code, 0, output.stdout + output.stderr);
  }
  const posts = f.requests.filter(req => req.method === 'POST' && req.route === '/api/tasks/');
  assert.deepEqual(posts.map(req => req.body.allowWebAccess), [false, true, undefined]);
});

test('create refuses invalid web access before sending any request', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'invalid.json');
  for (const allowWebAccess of ['false', null, 0, [], {}]) {
    fs.writeFileSync(file, JSON.stringify([{ title: 'First', project: 'Demo' },
      { id: 'second', title: 'Second', project: 'Demo', allowWebAccess }]));
    const output = await f.run(['create', file]);
    assert.equal(output.code, 2);
    assert.match(output.stdout + output.stderr, /second: allowWebAccess/);
  }
  const invalid = await f.run(['create', '--project', 'Demo', '--title', 'Single', '--allow-web-access', 'off']);
  assert.equal(invalid.code, 2);
  assert.match(invalid.stdout + invalid.stderr, /--allow-web-access must be true or false/);
  assert.equal(f.requests.length, 0);
});

test('bulk create refuses an unknown type or CLI before any write', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'invalid.json');
  for (const card of [{ type: 'story' }, { cli: 'gpt' }]) {
    fs.writeFileSync(file, JSON.stringify([{ title: 'A', project: 'Demo', ...card }]));
    const output = await f.run(['create', file]);
    assert.equal(output.code, 2); assert.equal(output.data.error, 'invalid-card');
  }
  assert.equal(f.requests.length, 0);
});

test('reroute changes CLI, model and level of a Ready card; a refused route preview names reroute', async t => {
  const f = await fixture(t);
  const output = await f.run(['reroute', 'claude', 'claude-opus-5-5', 'high', 'DEMO-5', '--project', 'Demo']);
  assert.equal(output.code, 0, output.stdout + output.stderr);
  const card = f.cards.get('DEMO-5');
  assert.deepEqual([card.cliType, card.model, card.thinkingLevel], ['claude', 'claude-opus-5-5', 'high']);
  const writes = f.requests.filter(req => req.method === 'PUT').map(req => [req.route, req.query, req.body]);
  assert.deepEqual(writes, [['/api/tasks/DEMO-5/cli-type', '?project=Demo', { cliType: 'claude' }],
    ['/api/tasks/DEMO-5/model', '?project=Demo', { model: 'claude-opus-5-5', thinkingLevel: 'high' }]]);
  assert.equal((await f.run(['reroute', 'gpt', 'm', 'high', 'DEMO-5'])).code, 2);

  f.state.refuseRoute = true;
  const refused = await f.run(['route', 'claude', 'claude-opus-5-5', 'high', 'DEMO-5', '--dry-run', '--project', 'Demo', '--host', 'runner-01'], { json: false });
  assert.equal(refused.code, 6, 'a 409 refusal exits with the conflict code');
  assert.match(refused.stderr, /host-route-unsupported/);
  assert.match(refused.stderr, /studio-op reroute claude claude-opus-5-5 high DEMO-5 --project "Demo"/);
});

test('origin and token configuration support env, explicit file, and config-relative file without writing tokens', async t => {
  const f = await fixture(t);
  const config = path.join(f.home, 'connection.json');
  fs.writeFileSync(config, JSON.stringify({ url: f.url, tokenFile: 'credential' }));
  assert.equal((await f.run(['quota'], { config: true, env: { STUDIO_OP_TOKEN: f.token } })).code, 0);
  assert.equal((await f.run(['quota'], { config: true, env: { AGENT_STUDIO_API_TOKEN: f.token } })).code, 0);
  assert.equal((await f.run(['quota', '--config', config], { config: true })).code, 0);
  assert.equal(fs.readFileSync(f.tokenFile, 'utf8'), f.token);
  assert.deepEqual(fs.readdirSync(f.home).sort(), ['.config', 'connection.json', 'credential', 'prompt.md']);
  assert.deepEqual(fs.readdirSync(path.join(f.home, '.config', 'agent-studio')), ['studio-op.json']);
  const invalid = await f.run(['post', 'https://elsewhere.invalid/api/echo', '{}']);
  assert.equal(invalid.code, 2); assert.match(invalid.data.message, /API path/);
});

for (const json of [true, false]) test(`watch emits each observed lane/escalation/red gate transition once (${json ? 'NDJSON' : 'text'}) and cleans up`, async t => {
  const f = await fixture(t);
  f.state.mutateAfterBaseline = true;
  const watched = await f.run(['watch', '--interval', '1', '--timeout', '3'], { json });
  if (json) {
    const events = watched.stdout.trim().split('\n').map(line => JSON.parse(line));
    assert.deepEqual(events.map(event => event.type), ['lane.changed', 'escalation.opened', 'gate.red', 'gate.red']);
    assert.equal(events[0].from, '2-ready'); assert.equal(events[0].to, '5e-escalated');
  }
  assert.equal(watched.code, 0);
  assert.equal(watched.stdout.split('\n').filter(line => line.includes('lane.changed')).length, 1);
  assert.equal(watched.stdout.split('\n').filter(line => line.includes('escalation.opened')).length, 1);
  assert.equal(watched.stdout.split('\n').filter(line => line.includes('gate.red')).length, 2);
  assert.equal(f.state.watcher, false);
  assert.ok(!fs.existsSync(path.join(f.home, '.config', 'agent-studio', 'studio-op-watch.lock')));
});


test('lane aliases match the existing server TaskStates contract', async t => {
  const f = await fixture(t);
  const source = fs.readFileSync(new URL('../../../contracts/TaskServer.Contracts/TaskStates.cs', import.meta.url), 'utf8');
  for (const name of ['Backlog', 'Preparation', 'OrchestratorPrep', 'Ready', 'Progress', 'FailedPickup', 'CodeNotComplete', 'AutoReview', 'HumanReview', 'Escalated']) {
    const canonical = source.match(new RegExp(`const string ${name} = "([^\"]+)"`))[1];
    const value = await f.run(['move', name, 'DEMO-1']);
    assert.equal(value.code, 0, value.stderr);
    assert.equal(f.cards.get('DEMO-1').state, canonical);
  }
});

test('deps resolves archived predecessors through card detail, outside the board snapshot', async t => {
  const f = await fixture(t);
  f.cards.get('DEMO-3').state = '7-archive';
  const value = await f.run(['deps', 'ready']);
  assert.equal(value.code, 0);
  assert.equal(value.data.edges.find(edge => edge.predecessor === 'DEMO-3').predecessorLane, '7-archive');
});


test('continuous watch stops with the lease code when the lease is taken over, and leaves the new holder\'s lease alone', async t => {
  const f = await fixture(t);
  f.state.heartbeatSeconds = 2;
  f.state.loseWatcher = true;
  f.state.mutateAfterBaseline = true;
  const value = await f.run(['watch', '--interval', '1', '--timeout', '5']);
  assert.equal(value.code, 28);
  assert.match(value.stderr, /watcher-lease-lost/);
  const lines = value.stdout.trim().split('\n').map(line => JSON.parse(line));
  assert.equal(lines[0].type, 'lane.changed');
  assert.equal(lines.at(-1).error, 'watcher-lease-lost');
  assert.ok(!f.requests.some(req => req.method === 'DELETE'), 'a lease taken over belongs to its new holder');
  assert.equal(f.requests.filter(req => req.route.endsWith('/heartbeat')).length, 1);
  assert.ok(!fs.existsSync(path.join(f.home, '.config', 'agent-studio', 'studio-op-watch.lock')));
});

// AGT-4734 item 17: a stale preflight proof follows a stall; the dependency explains it.
test('why ranks dependency waits before a stale preflight proof and says the proof refreshes on the next claim', async t => {
  const f = await fixture(t);
  f.state.stalePreflight = true;
  const value = await f.run(['why', 'DEMO-1']);
  assert.deepEqual(value.data.reasons.map(reason => reason.class), ['dependency', 'dispatch-rule', 'quota', 'admission', 'slot']);
  assert.equal(value.data.reasons[3].reason, 'ready-runner: Project repository preflight is missing or stale; refreshes on the next claim');
});

// AGT-4734 items 6 and 13: the create answer is { id, routing }; a lost answer or a rerun must not duplicate a card.
test('bulk create resolves keys from the create answer id and never creates a card twice', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'pair.json');
  fs.writeFileSync(file, JSON.stringify([{ id: 'a', title: 'Parser', project: 'Demo' }, { id: 'b', title: 'Consumer', project: 'Demo', dependsOn: ['a'] }]));
  f.state.loseCreateAnswers = 1;
  const first = await f.run(['create', file]);
  assert.equal(first.code, 0, first.stdout + first.stderr);
  assert.deepEqual(first.data.cards.map(card => [card.localId, card.key, card.recovered ?? false]), [['a', 'DEMO-6', true], ['b', 'DEMO-7', false]]);
  assert.match(first.stderr, /Studio has it as DEMO-6/);
  const posts = () => f.requests.filter(req => req.route === '/api/tasks/' && req.method === 'POST').length;
  assert.equal(posts(), 2, 'the lost answer is looked up, not sent again');
  assert.deepEqual(f.cards.get('DEMO-7').references.dependsOn, ['DEMO-6']);
  // A rerun of the same file reuses the cards of the earlier run.
  const again = await f.run(['create', file]);
  assert.equal(again.code, 0, again.stdout + again.stderr);
  assert.deepEqual(again.data.cards.map(card => [card.key, card.reused]), [['DEMO-6', true], ['DEMO-7', true]]);
  assert.equal(posts(), 2);
  assert.equal(f.cards.size, 7);
});

test('a create that failed before Studio stored the card is sent again once', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'one.json');
  fs.writeFileSync(file, JSON.stringify([{ title: 'Lonely', project: 'Demo' }]));
  f.state.failCreates = 1;
  const value = await f.run(['create', file]);
  assert.equal(value.code, 0, value.stdout + value.stderr);
  assert.match(value.stderr, /Studio has no such card; sending it again/);
  assert.equal(f.requests.filter(req => req.route === '/api/tasks/' && req.method === 'POST').length, 2);
  assert.equal([...f.cards.values()].filter(card => card.title === 'Lonely').length, 1);
});

// AGT-4734 items 11 and 14: existing keys in dependsOn, relatedTo in the file, route fields on a single create.
test('bulk create links existing cards by key and sets relatedTo; an unknown key stops it before any write', async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'linked.json');
  fs.writeFileSync(file, JSON.stringify([{ id: 'x', title: 'Follow-up', project: 'Demo', dependsOn: ['DEMO-2'], relatedTo: ['DEMO-3'] },
    { id: 'y', title: 'Second follow-up', project: 'Demo', dependsOn: ['x', 'DEMO-5'], relatedTo: ['x'] }]));
  const value = await f.run(['create', file]);
  assert.equal(value.code, 0, value.stdout + value.stderr);
  assert.deepEqual(f.cards.get('DEMO-6').references.dependsOn, ['DEMO-2']);
  assert.deepEqual(f.cards.get('DEMO-6').references.relatedTo, ['DEMO-3']);
  assert.deepEqual(f.cards.get('DEMO-7').references.dependsOn, ['DEMO-6', 'DEMO-5']);
  assert.deepEqual(f.cards.get('DEMO-7').references.relatedTo, ['DEMO-6']);
  fs.writeFileSync(file, JSON.stringify([{ title: 'Orphan', project: 'Demo', dependsOn: ['DEMO-99'] }]));
  const writes = f.requests.filter(req => req.method !== 'GET').length;
  const missing = await f.run(['create', file]);
  assert.equal(missing.code, 5);
  assert.equal(missing.data.error, 'unknown-card');
  assert.equal(f.requests.filter(req => req.method !== 'GET').length, writes);
  fs.writeFileSync(file, JSON.stringify([{ title: 'Typo', project: 'Demo', dependsOn: ['not a key'] }]));
  assert.equal((await f.run(['create', file])).code, 2);
});

test('single create takes mode, model, thinking and depends-on, and reaches Ready only after its edges', async t => {
  const f = await fixture(t);
  const value = await f.run(['create', '--project', 'Demo', '--title', 'Wire the parser', '--ready', '--mode', 'coding',
    '--model', 'demo-model', '--thinking', 'high', '--cli', 'codex', '--depends-on', 'DEMO-2', '--depends-on', 'DEMO-3']);
  assert.equal(value.code, 0, value.stdout + value.stderr);
  assert.equal(value.data.key, 'DEMO-6');
  assert.deepEqual(value.data.dependsOn, ['DEMO-2', 'DEMO-3']);
  const post = f.requests.find(req => req.route === '/api/tasks/' && req.method === 'POST');
  assert.deepEqual([post.body.targetState, post.body.mode, post.body.model, post.body.thinkingLevel, post.body.cliType],
    ['0-backlog', 'coding', 'demo-model', 'high', 'codex']);
  const references = f.requests.findIndex(req => req.route === '/api/tasks/DEMO-6/references');
  const promotion = f.requests.findIndex(req => req.route === '/api/tasks/DEMO-6/move');
  assert.ok(references >= 0 && references < promotion, 'the edges exist before the card reaches Ready');
  assert.equal(f.cards.get('DEMO-6').state, '2-ready');
  const plain = await f.run(['create', '--project', 'Demo', '--title', 'Plain'], { json: false });
  assert.equal(plain.code, 0, plain.stderr);
  assert.match(plain.stdout, /^Created DEMO-7 in 0-backlog of Demo\.$/m);
});

// AGT-4734 item 5: the board watch reconnects instead of ending on an unreachable or warming Studio.
test('continuous watch reads again with backoff after a 5xx or a warming index and still reports changes', { timeout: 30_000 }, async t => {
  const f = await fixture(t);
  f.state.mutateAfterBaseline = true;
  // The first two reads fail; the watch reads again with backoff, takes its baseline and reports the change after it.
  f.state.boardFailures.push(503, 202);
  const watched = await f.run(['watch', '--interval', '1', '--timeout', '9']);
  assert.equal(watched.code, 0, watched.stderr);
  assert.match(watched.stderr, /Board read failed \(unavailable\)/);
  assert.match(watched.stderr, /Board read failed \(task-index-warming\)/);
  const events = watched.stdout.trim().split('\n').map(line => JSON.parse(line));
  assert.deepEqual(events.map(event => event.type).slice(0, 2), ['lane.changed', 'escalation.opened']);
  assert.ok(f.requests.filter(req => req.route === '/api/tasks/grouped').length >= 4);
});

test('continuous watch gives the lease up with exit 28 when a heartbeat answers 401', { timeout: 30_000 }, async t => {
  const f = await fixture(t);
  f.state.heartbeatSeconds = 1;
  f.state.heartbeats.push(401);
  const value = await f.run(['watch', '--interval', '1', '--timeout', '10']);
  assert.equal(value.code, 28, value.stderr);
  assert.equal(JSON.parse(value.stdout.trim().split('\n').at(-1)).error, 'session-ended');
  assert.ok(f.requests.some(req => req.method === 'DELETE'), 'a lease studio-op may still hold is released');
});

// AGT-4734 item 16, AGT-4783: Git Bash turns /api/... into C:/Program Files/Git/api/... before Node sees it.
test('a path converted by Git Bash is restored from its api segment and named on stderr', async t => {
  const f = await fixture(t);
  for (const converted of ['C:/Program Files/Git/api/tasks/DEMO-1', 'D:/tools/PortableGit/api/tasks/DEMO-1', 'C:\\Program Files\\Git\\api\\tasks\\DEMO-1']) {
    const value = await f.run(['get', converted]);
    assert.equal(value.code, 0, value.stdout);
    assert.equal(value.data.answer.info.key, 'DEMO-1');
    assert.match(value.stderr, /Git Bash \(MSYS\) converted/);
    assert.match(value.stderr, /MSYS_NO_PATHCONV=1/);
  }
  assert.deepEqual(f.requests.map(req => req.route), Array(3).fill('/api/tasks/DEMO-1'));
  // The query survives; a card write through a restored path still takes the attention lease.
  const written = await f.run(['put', 'C:/Program Files/Git/api/tasks/DEMO-1/model?project=Demo', '{"model":"restored"}']);
  assert.equal(written.code, 0, written.stdout);
  assert.deepEqual(f.requests.slice(-2).map(req => [req.method, req.route, req.query]),
    [['POST', '/api/tasks/DEMO-1/attention', '?project=Demo'], ['PUT', '/api/tasks/DEMO-1/model', '?project=Demo']]);
  assert.equal(f.cards.get('DEMO-1').model, 'restored');
});

test('a converted path without an api segment fails with the named cause before any request', async t => {
  const f = await fixture(t);
  const value = await f.run(['get', 'C:/Program Files/Git/healthz']);
  assert.equal(value.code, 2);
  assert.equal(value.data.error, 'invalid-path');
  assert.match(value.data.message, /Git Bash \(MSYS\)/);
  assert.match(value.data.message, /MSYS_NO_PATHCONV=1/);
  assert.equal(f.requests.length, 0);
});

test('an API path without its leading slash is sent as the absolute path', async t => {
  const f = await fixture(t);
  const read = await f.run(['get', 'api/tasks/DEMO-1']);
  assert.equal(read.code, 0, read.stdout);
  assert.equal(read.data.answer.info.key, 'DEMO-1');
  const written = await f.run(['post', 'api/echo?probe=1', '{"value":1}']);
  assert.equal(written.code, 0, written.stdout);
  assert.deepEqual(f.requests.map(req => [req.route, req.query]), [['/api/tasks/DEMO-1', ''], ['/api/echo', '?probe=1']]);
  // A URL of another origin stays refused.
  const foreign = await f.run(['get', 'https://elsewhere.invalid/api/echo']);
  assert.equal(foreign.code, 2);
  assert.equal(foreign.data.error, 'invalid-path');
  assert.equal(f.requests.length, 2);
});

// AGT-4783: an 8 KB brief went through argv; on Windows the whole command line holds 32,767 characters.
test('put and post read the body from --body-file and from stdin', async t => {
  const f = await fixture(t);
  const brief = { model: 'from-file', brief: 'Fix the parser. '.repeat(4096) };
  const file = path.join(f.home, 'brief.json');
  fs.writeFileSync(file, JSON.stringify(brief));
  assert.ok(fs.statSync(file).size > 40 * 1024);
  const filed = await f.run(['put', '/api/tasks/DEMO-1/model', '--body-file', file]);
  assert.equal(filed.code, 0, filed.stdout);
  assert.deepEqual(f.requests.at(-1).body, brief);
  assert.equal(f.requests.at(-1).ifMatch, '"1"', 'the card write is fenced like an inline body');
  assert.equal(f.cards.get('DEMO-1').model, 'from-file');

  const piped = await f.run(['post', 'api/echo', '-'], { stdin: Readable.from([Buffer.from('{"brief":'), Buffer.from('"from stdin"}')]) });
  assert.equal(piped.code, 0, piped.stdout);
  assert.deepEqual(piped.data.answer.body, { brief: 'from stdin' });
  const option = await f.run(['post', '/api/echo', '--body-file', '-'], { stdin: Readable.from(['[1,2]']) });
  assert.equal(option.code, 0, option.stdout);
  assert.deepEqual(option.data.answer.body, [1, 2]);
  assert.equal(f.requests.filter(req => req.route === '/api/echo').length, 2);
});

test('a body that is not JSON, missing, given twice or unreadable is refused before any request', async t => {
  const f = await fixture(t);
  const broken = path.join(f.home, 'broken.json');
  fs.writeFileSync(broken, '{"model":');
  const cases = [
    [['put', '/api/tasks/DEMO-1/model', '--body-file', broken], {}, 'invalid-json'],
    [['post', '/api/echo', '-'], { stdin: Readable.from(['not json']) }, 'invalid-json'],
    [['post', '/api/echo', '-'], { stdin: Readable.from([]) }, 'invalid-json'],
    [['post', '/api/echo', '{}', '--body-file', broken], {}, 'body-ambiguous'],
    [['post', '/api/echo'], {}, 'missing-argument'],
    [['post', '/api/echo', '--body-file', path.join(f.home, 'absent.json')], {}, 'text-file-unreadable'],
    [['get', '/api/echo', '--body-file', broken], {}, 'unknown-option'],
  ];
  for (const [args, options, error] of cases) {
    const value = await f.run(args, options);
    assert.equal(value.code, 2, `${args.join(' ')}: ${value.stdout}`);
    assert.equal(value.data.error, error, args.join(' '));
  }
  assert.equal(f.requests.length, 0);
});

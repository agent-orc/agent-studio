// Real HTTP fake, isolated per test. It rejects writes without both lease and current revision.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { fakeToken, reviewProjection } from './fake-studio.mjs';

async function fixture(t) {
  const token = fakeToken();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-working-set-'));
  const tokenFile = path.join(home, 'credential');
  writePrivateFile(tokenFile, token);
  const prompt = path.join(home, 'prompt.md');
  fs.writeFileSync(prompt, 'Fix the parser.\n');
  const cards = new Map([
    ['DEMO-1', { key: 'DEMO-1', id: 'one', projectName: 'Demo', state: '2-ready', order: 2, cliType: 'codex', model: 'test-model', thinkingLevel: 'high', references: { dependsOn: ['DEMO-2'], relatedTo: ['DEMO-3'] } }],
    ['DEMO-2', { key: 'DEMO-2', id: 'two', projectName: 'Demo', state: '3-progress', cliType: 'claude', references: { dependsOn: [] } }],
    ['DEMO-3', { key: 'DEMO-3', id: 'three', projectName: 'Demo', state: '5-human-review', orchestratorVerdict: 'accept', reviewProjection: reviewProjection(), references: { dependsOn: [] }, integration: { status: 'integrated' } }],
    ['DEMO-4', { key: 'DEMO-4', id: 'four', projectName: 'Demo', state: '5e-escalated', parkedBlocker: { parkedAt: '2026-11-25T10:00:00Z', reason: 'Need clarification.\nSecond line.' }, references: { dependsOn: [] } }],
    ['DEMO-5', { key: 'DEMO-5', id: 'five', projectName: 'Demo', state: '2-ready', order: 1, model: 'other-model', thinkingLevel: 'low', references: { dependsOn: ['DEMO-3'] } }],
  ]);
  const requests = [];
  let routePreview;
  const revisions = new Map();
  const leases = new Set();
  const state = { cards, requests, ignoreReorder: false, refuse: null, stale: false, blocked: true, boardReads: 0, mutateAfterBaseline: false, red: false, watcher: false, heartbeatSeconds: 30, loseWatcher: false,
    loseCreateAnswers: 0, failCreates: 0, heartbeats: [], boardFailures: [] };
  const refusal = 'Completion refused: ' + 'The delivery has not reached the integration branch. '.repeat(20) + 'Final refusal detail.';
  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url, 'http://localhost');
    const route = url.pathname;
    let text = '';
    for await (const chunk of req) text += chunk;
    const body = text ? JSON.parse(text) : undefined;
    requests.push({ method: req.method, route, query: url.search, body, ifMatch: req.headers['if-match'], auth: req.headers.authorization, approval: req.headers['x-operator-approval'] });
    const send = (status, answer) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(answer)); };
    if (req.headers.authorization !== `Bearer ${token}`) return send(401, { error: 'unauthenticated' });
    const routeRequests = '/api/projects/Demo/operator-admission/route-change/requests';
    if (route === routeRequests && req.method === 'POST') {
      routePreview = {
        request: { id: 'preview-1', target: body.target, expiresAt: '2026-11-28T00:00:00Z',
          route: { cli: body.cli, model: body.model, thinking: body.thinking, pin: body.pin },
          host: { name: body.host } },
        applyDigest: 'frozen-request-digest',
      };
      return send(200, routePreview);
    }
    if (route === `${routeRequests}/preview-1` && req.method === 'GET') return send(200, routePreview);
    if (route === `${routeRequests}/preview-1/apply` && req.method === 'POST')
      return req.headers['x-operator-approval'] === 'approval-1'
        ? send(200, { status: 'applied' }) : send(403, { code: 'approval-required', approvalId: 'approval-1' });
    if (route === '/api/watch-paths') return send(200, [{ name: 'Demo', path: '/resolved/demo', rootPath: '/wrong/repository' }]);
    if (route === '/api/tasks/archive') return send(200, { total: 12, items: [] });
    if (route === '/api/tasks/grouped') {
      // Scripted failed board reads: a status code, 202 meaning the index still warms.
      const failed = state.boardFailures.shift();
      if (failed === 202) return send(202, { state: 'warming', reason: 'task-index-warming' });
      if (failed) return send(failed, { error: 'unavailable' });
      state.boardReads++;
      if (state.mutateAfterBaseline && state.boardReads === 2) {
        cards.get('DEMO-1').state = '5e-escalated';
        cards.get('DEMO-1').parkedBlocker = { reason: 'Escalated now', parkedAt: '2026-11-27T10:00:00Z' };
        state.red = true;
      }
      const values = [...cards.values()].filter(card => card.state !== '7-archive');
      const laneNames = { '2-ready': 'ready', '3-progress': 'progress', '5-human-review': 'humanReview', '5e-escalated': 'escalated' };
      const grouped = Object.groupBy(values.sort((a, b) => (a.order ?? 999) - (b.order ?? 999)), card => laneNames[card.state] ?? card.state);
      grouped.review = values.filter(card => card.state === '4-auto-review');
      return send(200, grouped);
    }
    // The server's claim order within one project: by order, unplaced cards last.
    const readyOf = project => [...cards.values()].filter(card => card.state === '2-ready' && (!project || card.projectName === project))
      .sort((a, b) => (a.order ?? 999) - (b.order ?? 999));
    if (route === '/api/tasks/ready-queue' && req.method === 'GET') {
      const project = url.searchParams.get('project');
      return send(200, { cards: readyOf(project).map((card, index) => ({ position: index + 1, projectPosition: index + 1,
        key: card.key, id: card.id, project: card.projectName, watchPath: '/resolved/demo', order: card.order ?? 999,
        cliType: card.cliType, model: card.model, thinkingLevel: card.thinkingLevel })) });
    }
    if (route === '/api/tasks/reorder' && req.method === 'POST') {
      if (!state.ignoreReorder) body.jobs.forEach((job, index) => {
        const card = [...cards.values()].find(item => item.id === job.jobId && job.watchPath === '/resolved/demo');
        if (card) card.order = index + 1;
      });
      return send(200, {});
    }
    if (route === '/api/operator/batch-triage') return send(200, { projects: [{ project: 'Demo',
      flights: [{ batchId: 'batch-1', phase: state.red ? 'red' : 'running', phaseReason: state.red ? 'Tests failed' : null }],
      members: state.red ? [{ taskKey: 'DEMO-5', red: true, status: 'red' }] : [] }] });
    if (route === '/api/projects/Demo/batch-gate/state') return send(200, { gateSlots: { busy: 1, total: 2 }, pending: [{ taskKey: 'DEMO-3' }] });
    if (route === '/api/operator/capacity') return send(200, { quota: [{ cliType: 'codex', fresh: true,
      snapshot: { subscriptionKey: 'subscription-1', windows: [{ label: 'weekly', usedPct: 64, resetAt: '2026-11-28T00:00:00Z' }] } }] });
    if (route === '/api/runner/auto-review-queue') return send(200, {
      pendingReviewAttempts: 1, oldestPendingTaskKey: 'DEMO-6', oldestPendingAttemptId: 'review-6',
      reviewPlacements: state.reviewPlacement ? [
        { attemptId: 'review-6', taskKey: 'DEMO-6', executorId: 'kori-review', observedAt: '2026-12-07T09:52:00Z',
          placement: { decision: 'admit', reason: 'review-host-other-hosts-loaded', codingHostId: 'kori', yieldingSince: null,
            detail: "Every other review host with a free slot is above its load target; coding host 'kori' reviews it. runner-01: load gate closed at 3.4 per core (threshold 1.5), load 40.8 on 12 cores." } },
        { attemptId: 'review-9', taskKey: 'DEMO-9', executorId: 'kori-review', observedAt: '2026-12-07T09:52:00Z',
          placement: { decision: 'admit', reason: 'review-host-no-other-host', codingHostId: 'kori', detail: 'Other card.' } },
      ] : [],
    });
    if (route === '/api/operator/coding-capacity') return send(200, {
      fleet: {}, projects: [{ project: 'Demo', totalSlots: 1, usedSlots: state.blocked ? 1 : 0, freeSlots: state.blocked ? 0 : 1,
        cards: [{ cardKey: 'DEMO-1', blocks: state.blocked ? [
          // Studio before AGT-4734 published a stale preflight proof first and with this label.
          ...(state.stalePreflight ? [{ class: 'admission', reason: 'ready-runner: Project repository preflight is missing or stale; awaiting delivery proof' }] : []),
          { class: 'dependency', reason: 'waits for DEMO-2', dependency: 'DEMO-2' },
          { class: 'dispatch-rule', reason: 'Last observed claim refusal: route denied' },
          { class: 'quota', reason: 'Wait until reset' }] : [] }] }],
      subscriptions: [{ cliType: 'codex', subscriptionKey: 'subscription-1', window: 'weekly', usedPercent: 64, resetAt: '2026-11-28T00:00:00Z', status: 'fresh' }],
    });
    if (route === '/api/operator/watcher/lease' && req.method === 'POST') {
      state.watcher = true;
      return send(200, { lease: { leaseId: 'watch-1', heartbeatSeconds: state.heartbeatSeconds } });
    }
    if (route === '/api/operator/watcher/lease/watch-1/heartbeat') {
      const scripted = state.heartbeats.shift();
      if (scripted) return send(scripted, { error: scripted === 401 ? 'session-ended' : 'unavailable' });
      return state.loseWatcher ? send(409, { error: 'watcher-lease-lost', holder: 'owner' }) : send(200, {});
    }
    if (route === '/api/operator/watcher/lease/watch-1' && req.method === 'DELETE') { state.watcher = false; return send(200, {}); }
    if (route === '/api/operator/log') return send(200, {});
    if (route === '/api/auth/operator-session/batches' && req.method === 'POST')
      return send(200, { id: 'opb_1', state: 'executed', items: body.items.map(item =>
        ({ request: item, state: 'executed', resultReason: 'Owner confirmed' })) });
    if (route === '/api/echo') return send(200, { method: req.method, body, echoed: token });
    if ((route === '/api/tasks' || route === '/api/tasks/') && req.method === 'POST') {
      // A 5xx before Studio stored anything.
      if (state.failCreates > 0) { state.failCreates--; return send(503, { error: 'unavailable' }); }
      const key = `DEMO-${cards.size + 1}`;
      const card = { key, id: `created-${cards.size}`, projectName: 'Demo', state: body.targetState,
        title: body.title, mode: body.mode, cliType: body.cliType, model: body.model, thinkingLevel: body.thinkingLevel, references: {},
        creationSource: body.creationSource, createdAt: new Date().toISOString() };
      cards.set(key, card);
      // A timed-out POST: Studio created the card, but its answer never arrives.
      if (state.loseCreateAnswers > 0) { state.loseCreateAnswers--; return req.socket.destroy(); }
      // The live create route answers { id, routing } without the key (AGT-4734).
      return send(200, { id: card.id, routing: null });
    }
    const match = route.match(/^\/api\/tasks\/([^/]+)(\/.*)?$/);
    if (match) {
      // Like the server, a card is found by its key or by its storage id.
      const key = [...cards.keys()].find(name => name === decodeURIComponent(match[1]) || cards.get(name).id === decodeURIComponent(match[1]));
      const card = cards.get(key);
      const suffix = match[2] ?? '';
      if (!card) return send(404, { error: 'not-found' });
      if (req.method === 'GET' && !suffix) return send(200, { info: card });
      if (req.method === 'GET' && suffix === '/review-projection') return send(200, reviewProjection());
      const revision = revisions.get(key) ?? 1;
      if (suffix === '/attention') {
        if (state.refuse === 'attention') return send(409, { error: 'attention-held', holder: 'owner' });
        leases.add(key);
        return send(200, { lease: { holder: 'fake-operator' }, revision: `"${revision}"` });
      }
      if (!leases.has(key)) return send(409, { error: 'attention-lease-required' });
      if (!req.headers['if-match']) return send(428, { error: 'card-revision-required' });
      if (state.stale || req.headers['if-match'] !== `"${revision}"`) return send(412, { error: 'stale-card-revision' });
      if (state.refuse === key && suffix === '/move') return send(409, { error: refusal, context: 'integration' });
      revisions.set(key, revision + 1);
      leases.delete(key);
      if (suffix === '/move') {
        // Like the server, the slot applies only to a lane change.
        if (body.targetState === '2-ready' && body.targetIndex === 0 && card.state !== '2-ready') {
          for (const other of cards.values()) if (other.state === '2-ready') other.order = (other.order ?? 0) + 1;
          card.order = 0;
        }
        card.state = body.targetState;
      }
      if (suffix === '/continue') { card.state = '2-ready'; return send(202, { status: 'queued' }); }
      if (suffix === '/references') card.references = body;
      if (suffix === '/model') card.model = body.model;
      if (suffix === '/cli-type') card.cliType = body.cliType;
      if (suffix === '/thinking-level') card.thinkingLevel = body.thinkingLevel;
      return send(200, { updated: true, echoed: token });
    }
    return send(404, { error: 'not-found' });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const url = `http://127.0.0.1:${server.address().port}`;
  // The config url is the origin every credential belongs to; STUDIO_OP_URL below only repeats it.
  fs.mkdirSync(path.join(home, '.config', 'agent-studio'), { recursive: true, mode: 0o700 });
  fs.writeFileSync(path.join(home, '.config', 'agent-studio', 'studio-op.json'), JSON.stringify({ url }));
  t.after(async () => { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); fs.rmSync(home, { recursive: true, force: true }); });
  async function run(args, { json = true, env = {}, config = false } = {}) {
    let stdout = '', stderr = '';
    const code = await main([...args, ...(json ? ['--json'] : []), ...(config ? [] : ['--token-file', tokenFile])], {
      home, env: { STUDIO_OP_URL: url, ...env }, stdout: { write: value => { stdout += value; } }, stderr: { write: value => { stderr += value; } },
    });
    assert.ok(!stdout.includes(token) && !stderr.includes(token), 'no output exposes the loaded token');
    return { code, stdout, stderr, data: json && stdout && args[0] !== 'watch' ? JSON.parse(stdout) : null };
  }
  return { ...state, state, run, home, token, tokenFile, prompt, url, refusal };
}

for (const json of [true, false]) test(`working-set commands have ${json ? 'JSON' : 'compact text'} output and enforce each card fence`, async t => {
  const f = await fixture(t);
  const file = path.join(f.home, 'cards.json');
  fs.writeFileSync(file, JSON.stringify([
    { id: 'first', title: 'First', project: 'Demo', mode: 'coding', type: 'feature', level: 'high', cli: 'codex', model: 'demo-model', prompt: 'Implement one.',
      summary: '  Adds the parser.  ' },
    { id: 'second', title: 'Second', project: 'Demo', dependsOn: ['first'] },
  ]));
  const commands = [['snap'], ['card', 'DEMO-1', 'DEMO-3'], ['ready'], ['deps', 'ready'],
    ['continue', 'DEMO-4', f.prompt, 'high', 'codex', 'demo-model'], ['move', 'humanReview', 'DEMO-1', 'DEMO-2'],
    ['top', 'DEMO-1', 'DEMO-2'], ['route', 'codex', 'new-model', 'low', 'DEMO-1', '--project', 'Demo', '--host', 'coding-runner'],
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
  assert.deepEqual(scopedRoute.body, { kind: 'card', target: 'DEMO-1', cli: 'codex', model: 'new-model',
    thinking: 'low', pin: 'preference', host: 'coding-runner' });
  assert.equal(f.cards.get('DEMO-1').thinkingLevel, 'high', 'preview does not edit the current route');
  const continued = f.requests.find(req => req.route.endsWith('/continue'));
  assert.deepEqual(continued.body, { prompt: 'Fix the parser.\n', mode: 'continue', model: 'demo-model', cliType: 'codex', thinkingLevel: 'high' });
  const create = f.requests.filter(req => req.route === '/api/tasks/' && req.method === 'POST');
  assert.ok(create.every(req => req.body.targetState === '0-backlog' && req.body.watchPath === '/resolved/demo'));
  assert.equal(create[0].body.mode, 'coding'); assert.equal(create[0].body.thinkingLevel, 'high');
  assert.equal(create[0].body.model, 'demo-model'); assert.equal(create[0].body.promptMarkdown, 'Implement one.');
  // AGT-4782: a bulk card's summary travels with the create; a card without one sends none.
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

test('a review route previews one step and redeems the same exact approval request', async t => {
  const f = await fixture(t);
  const preview = await f.run(['routing', 'set-step', '--step', 'aspect-code-quality', '--cli', 'codex',
    '--model', 'gpt-6-sol', '--thinking', 'medium', '--project', 'Demo', '--host', 'review-runner']);
  assert.equal(preview.code, 0, preview.stderr);
  const apply = ['routing', 'apply', 'preview-1', '--project', 'Demo'];
  assert.equal((await f.run([...apply, '--force'])).code, 2);
  assert.notEqual((await f.run(apply)).code, 0);
  assert.equal((await f.run([...apply, '--approval', 'approval-1'])).code, 0);
  const writes = f.requests.filter(req => req.method === 'POST' && req.route.endsWith('/apply'));
  assert.equal(writes.length, 2);
  assert.deepEqual(writes[0].body, writes[1].body);
  assert.deepEqual(writes[1].body, { digest: 'frozen-request-digest', target: 'aspect-code-quality',
    route: { cli: 'codex', model: 'gpt-6-sol', thinking: 'medium', pin: 'preference' }, reviewAttemptId: null });
  assert.equal(writes[1].approval, 'approval-1');
  assert.ok(!f.requests.some(req => req.method === 'PUT' && req.route.endsWith('/pipeline-step')));
});

test('snap renders lane counts, running CLI, dated escalation first line, accept verdict, slots, pending work and batches', async t => {
  const f = await fixture(t);
  const value = await f.run(['snap']);
  assert.equal(value.data.counts['2-ready'], 2);
  assert.equal(value.data.counts['7-archive'], 12);
  assert.equal(value.data.progress[0].cli, 'claude');
  assert.deepEqual(value.data.escalated[0], { key: 'DEMO-4', date: '2026-11-25T10:00:00Z', reason: 'Need clarification.' });
  assert.equal(value.data.acceptedReview[0].key, 'DEMO-3');
  assert.deepEqual(value.data.gates[0].slots, { busy: 1, total: 2 });
  assert.equal(value.data.gates[0].pending.length, 1); assert.equal(value.data.batches[0].batchId, 'batch-1');
  assert.deepEqual((await f.run(['quota'])).data.subscriptions[0], { cliType: 'codex', subscriptionKey: 'subscription-1', window: 'weekly', usedPercent: 64, resetAt: '2026-11-28T00:00:00Z', status: 'fresh' });
  assert.deepEqual((await f.run(['ready'])).data.cards.map(card => card.key), ['DEMO-5', 'DEMO-1']);
  assert.deepEqual((await f.run(['deps', 'ready'])).data.edges.map(edge => edge.predecessorLane), ['5-human-review', '3-progress']);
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
  assert.deepEqual(moves.map(req => [req.route, req.body]), [['/api/tasks/DEMO-4/move', { targetState: '2-ready', targetIndex: 0 }]]);
  assert.match(value.stdout, /DEMO-5 1 in Ready of Demo\nDEMO-4 2 in Ready of Demo\nDEMO-1 3 in Ready of Demo/);
  assert.equal((await f.run(['top', 'DEMO-1', 'DEMO-1'])).code, 2);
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
  await f.run(['top', 'DEMO-2', 'DEMO-1', 'DEMO-5']);
  assert.deepEqual(readyKeys(f), ['DEMO-2', 'DEMO-1', 'DEMO-5']);
  const moved = await f.run(['move', 'humanReview', 'DEMO-2', 'MISSING', 'DEMO-1']);
  assert.equal(moved.code, 5); assert.equal(moved.data.answer.completed[0].key, 'DEMO-2');
  f.cards.get('DEMO-2').reviewProjection = reviewProjection();
  const accepted = await f.run(['accept', 'DEMO-2', 'DEMO-3']);
  assert.equal(accepted.code, 0); assert.equal(accepted.data.items.length, 2);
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

// AGT-4734 item 16: Git Bash turns /api/... into C:/Program Files/Git/api/... before Node sees it.
test('a path converted by Git Bash names the cause and MSYS_NO_PATHCONV', async t => {
  const f = await fixture(t);
  const value = await f.run(['get', 'C:/Program Files/Git/api/operator/coding-capacity']);
  assert.equal(value.code, 2);
  assert.match(value.data.message, /Git Bash \(MSYS\)/);
  assert.match(value.data.message, /MSYS_NO_PATHCONV=1/);
  assert.equal(f.requests.length, 0);
});

// The board Studio of the working-set tests: a real HTTP fake, isolated per test, that rejects card
// writes without both the attention lease and the current revision. Shared with json-output.test.mjs.
import assert from 'node:assert/strict';
import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { fakeToken, reviewProjection } from './fake-studio.mjs';

export async function boardStudio(t) {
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
    runs: new Map(), claimOnAttention: null, ignoreClear: false,
    loseCreateAnswers: 0, failCreates: 0, heartbeats: [], boardFailures: [],
    // 'id-only' is a Studio before AGT-4742; 'keyed' also answers the card's taskKey. warming: 202 answers of the card detail.
    createAnswer: 'id-only', warming: 0, refuseRoute: false };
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
      if (state.refuseRoute) return send(409, { error: 'host-route-unsupported' });
      routePreview = {
        request: { id: 'preview-1', target: body.target, expiresAt: '2026-11-28T00:00:00Z',
          route: { cli: body.cli, model: body.model, thinking: body.thinking, pin: body.pin },
          host: { name: body.host } },
        applyDigest: 'frozen-request-digest',
      };
      return send(200, routePreview);
    }
    // After an accepted review the request also carries the digests that extend or undo it.
    if (route === `${routeRequests}/preview-1` && req.method === 'GET')
      return send(200, routePreview && { ...routePreview, extendDigest: 'extend-digest', undoDigest: 'undo-digest' });
    if (/^\/preview-1\/(apply|extend|undo)$/.test(route.slice(routeRequests.length)) && req.method === 'POST')
      return req.headers['x-operator-approval'] === 'approval-1'
        ? send(200, { status: 'applied' }) : send(403, { code: 'approval-required', approvalId: 'approval-1' });
    if (route === '/api/watch-paths') return send(200, [{ name: 'Demo', path: '/resolved/demo', rootPath: '/wrong/repository' }]);
    if (route === '/api/tasks/archive') return send(200, { total: 12, items: [] });
    const attemptPath = '/api/attempts/tasks/';
    if (route.startsWith(attemptPath) && req.method === 'GET') {
      const currentRunAttempt = state.runs.get(decodeURIComponent(route.slice(attemptPath.length))) ?? null;
      return send(200, { currentRunAttempt, runAttempts: currentRunAttempt ? [currentRunAttempt] : [] });
    }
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
      lastEmptyReviewClaims: state.startMemoryHold ? ['kori-review', 'kori-review-2'].map(executorId => ({
        executorId, instanceId: `${executorId}:1`, reason: 'host-start-memory', admissionReason: null,
        observedAt: '2026-12-27T04:05:00Z', detail: state.startMemoryHold })) : [],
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
        title: body.title, mode: body.mode, cliType: body.cliType, model: body.model, thinkingLevel: body.thinkingLevel, summary: body.summary, references: {},
        creationSource: body.creationSource, createdAt: new Date().toISOString() };
      cards.set(key, card);
      // A timed-out POST: Studio created the card, but its answer never arrives.
      if (state.loseCreateAnswers > 0) { state.loseCreateAnswers--; return req.socket.destroy(); }
      // A changed or incomplete answer: neither a key nor an id to read the card detail by.
      if (state.createAnswer === 'malformed') return send(200, {});
      // A Studio before AGT-4742 answers { id, routing } without the key (AGT-4734).
      return send(200, state.createAnswer === 'keyed' ? { id: card.id, taskKey: key, routing: null } : { id: card.id, routing: null });
    }
    const match = route.match(/^\/api\/tasks\/([^/]+)(\/.*)?$/);
    if (match) {
      // Like the server, a card is found by its key or by its storage id.
      const key = [...cards.keys()].find(name => name === decodeURIComponent(match[1]) || cards.get(name).id === decodeURIComponent(match[1]));
      const card = cards.get(key);
      const suffix = match[2] ?? '';
      if (!card) return send(404, { error: 'not-found' });
      if (req.method === 'GET' && !suffix && state.warming > 0) { state.warming--; return send(202, { reason: 'task-index-warming' }); }
      if (req.method === 'GET' && !suffix) return send(200, { info: card });
      if (req.method === 'GET' && suffix === '/review-projection') return send(200, reviewProjection());
      const revision = revisions.get(key) ?? 1;
      if (suffix === '/attention') {
        if (state.refuse === 'attention') return send(409, { error: 'attention-held', holder: 'owner' });
        if (state.claimOnAttention === key) card.state = '3-progress';
        leases.add(key);
        return send(200, { lease: { holder: 'fake-operator' }, revision: `"${revision}"` });
      }
      if (!leases.has(key)) return send(409, { error: 'attention-lease-required' });
      if (!req.headers['if-match']) return send(428, { error: 'card-revision-required' });
      if (state.stale === true || state.stale === key || req.headers['if-match'] !== `"${revision}"`)
        return send(412, { error: 'stale-card-revision' });
      if (suffix === '/move' && body.expectedSourceState && body.expectedSourceState !== card.state)
        return send(409, { error: 'lane-changed', message: `The card left ${body.expectedSourceState}.`, state: card.state });
      if (state.refuse === key && suffix === '/move') return send(409, { error: refusal, context: 'integration' });
      revisions.set(key, revision + 1);
      leases.delete(key);
      if (suffix === '/dispatch-rejection' && req.method === 'DELETE') {
        if (card.executionLocation && !state.ignoreClear) card.executionLocation.lastRejection = null;
        return send(200, { message: 'The refusal is cleared; the next dispatch tick offers the card again.' });
      }
      if (suffix === '/move') {
        // Like the server, the slot applies only to a lane change.
        if (body.targetState === '2-ready' && body.targetIndex === 0 && card.state !== '2-ready') {
          for (const other of cards.values()) if (other.state === '2-ready') other.order = (other.order ?? 0) + 1;
          card.order = 0;
        }
        // The server's brief check reads the stored summary when a card enters Ready.
        if (body.targetState === '2-ready' && card.state !== '2-ready') (state.briefChecks ??= []).push({ key: card.key, summary: card.summary });
        card.state = body.targetState;
      }
      if (suffix === '/continue') { card.state = '2-ready'; return send(202, { status: 'queued' }); }
      if (suffix === '/references') card.references = body;
      // Like SetJobModel, the model route also takes an explicit thinking level.
      if (suffix === '/model') { card.model = body.model; if (body.thinkingLevel) card.thinkingLevel = body.thinkingLevel; }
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
  async function run(args, { json = true, env = {}, config = false, stdin = null } = {}) {
    let stdout = '', stderr = '';
    const code = await main([...args, ...(json ? ['--json'] : []), ...(config ? [] : ['--token-file', tokenFile])], {
      home, env: { STUDIO_OP_URL: url, ...env }, stdout: { write: value => { stdout += value; } }, stderr: { write: value => { stderr += value; } }, stdin,
    });
    assert.ok(!stdout.includes(token) && !stderr.includes(token), 'no output exposes the loaded token');
    return { code, stdout, stderr, data: json && stdout && args[0] !== 'watch' ? JSON.parse(stdout) : null };
  }
  return { ...state, state, run, home, token, tokenFile, prompt, url, refusal };
}

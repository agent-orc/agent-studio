// AGT-4780: queue, claims and why without a key, replaying the stall of 6 and 7 December 2026:
// kori-coding had 7 free slots and was refused the head card AGT-4745 every 7 seconds
// (a pending completion) while AGT-4753 and AGT-4754 waited behind it.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { fakeToken, startFakeStudio } from './fake-studio.mjs';

const PENDING = 'The current attempt owns pending completion.';
const kori = { runnerId: 'runner-k', runnerName: 'kori-coding' };

function scenario() {
  const ready = (key, model, level) => ({ key, id: key.toLowerCase(), project: 'agent-studio', watchPath: '/demo/app',
    order: 999, enteredLaneAt: '2026-12-06T22:00:00Z', cliType: 'claude', model, thinkingLevel: level });
  const runner = { ...kori, totalSlots: 8, usedSlots: 1, freeSlots: 7, admissibleSlots: 7 };
  return {
    now: '2026-12-07T00:00:00Z',
    ready: [ready('AGT-4745', 'claude-opus-5-5', 'high'), ready('AGT-4753', 'claude-sonnet-5-5', 'medium'),
      ready('AGT-4754', 'claude-opus-5-5', 'xhigh'), ready('AGT-4760', 'claude-sonnet-5-5', 'low')],
    capacity: {
      fleet: { project: null, totalSlots: 8, usedSlots: 1, freeSlots: 7, runners: [runner], cards: [] },
      projects: [{ project: 'agent-studio', totalSlots: 8, usedSlots: 1, freeSlots: 7, admissibleSlots: 7, ready: 4,
        claimableNow: 2, cause: '2 claimable cards for 7 free slots; plan more cards.',
        projectLimit: { used: 1, limit: 4, cards: ['AGT-4740'] }, runners: [runner],
        cards: [
          { cardKey: 'AGT-4745', blocks: [{ class: 'dispatch-rule', reason: `Last claim refusal: completion-pending: ${PENDING}` }] },
          { cardKey: 'AGT-4753', blocks: [] },
          { cardKey: 'AGT-4754', blocks: [] },
          { cardKey: 'AGT-4760', blocks: [{ class: 'dependency', reason: 'waits for AGT-4745', dependency: 'AGT-4745' }] },
        ] }],
      subscriptions: [],
    },
    decisions: [
      { kind: 'claimed', runnerId: 'runner-o', runnerName: 'other-coding', project: 'agent-studio', taskKey: 'AGT-4700',
        code: null, reason: null, firstAtUtc: '2026-12-06T23:30:00Z', lastAtUtc: '2026-12-06T23:30:00Z', count: 1 },
      { kind: 'starvation', runnerId: null, runnerName: null, project: null, taskKey: null, code: null, reason: null,
        firstAtUtc: '2026-12-06T23:55:00Z', lastAtUtc: '2026-12-06T23:55:00Z', count: 1, waitingTasks: 3, availableSlots: 7,
        causes: [{ project: 'agent-studio', taskKey: 'AGT-4745', cause: `completion-pending: ${PENDING}` },
          { project: 'agent-studio', taskKey: 'AGT-4753', cause: 'no claim refusal recorded' }] },
      { kind: 'claimed', ...kori, project: 'agent-studio', taskKey: 'AGT-4741', code: null, reason: null,
        firstAtUtc: '2026-12-06T23:58:00Z', lastAtUtc: '2026-12-06T23:58:00Z', count: 1 },
      { kind: 'rejected', ...kori, project: 'agent-studio', taskKey: 'AGT-4754', code: 'host-capability-missing',
        reason: 'kori-coding does not accept claude-opus-5-5 at xhigh.', firstAtUtc: '2026-12-06T23:53:00Z',
        lastAtUtc: '2026-12-06T23:59:53Z', count: 60 },
      { kind: 'lease-refused', ...kori, project: 'agent-studio', taskKey: 'AGT-4745', code: 'completion-pending',
        reason: PENDING, firstAtUtc: '2026-12-06T23:53:00Z', lastAtUtc: '2026-12-06T23:59:53Z', count: 60 },
    ],
  };
}

async function fixture(t, dispatch = scenario()) {
  const studio = await startFakeStudio({ dispatch });
  const token = fakeToken();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-queue-'));
  const tokenFile = path.join(home, 'credential');
  writePrivateFile(tokenFile, token);
  // The config url is the origin the credential belongs to (AGT-4733).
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
  return { studio, run };
}

test('queue names the head card\'s pending completion with its runner and a reason for every Ready card', async t => {
  const f = await fixture(t);
  const before = f.studio.requests.length;
  const { code, data } = await f.run(['queue']);
  assert.equal(code, 0);
  assert.deepEqual(data.cards.map(card => card.key), ['AGT-4745', 'AGT-4753', 'AGT-4754', 'AGT-4760']);
  assert.deepEqual(data.cards.map(card => card.reason.class), ['pending-completion', 'claimable', 'capability', 'dependency']);
  assert.ok(data.cards.every(card => card.reason.reason));
  const head = data.cards[0].reason;
  assert.equal(head.runner, 'kori-coding');
  assert.equal(head.code, 'completion-pending');
  assert.equal(head.reason, PENDING);
  assert.match(data.cards[1].reason.reason, /no claim refusal recorded/);
  assert.equal(data.cards[2].reason.runner, 'kori-coding', 'a refusal only in the claim record still names the card and runner');
  assert.deepEqual(data.projects[0].limit, { used: 1, limit: 4, cards: ['AGT-4740'] });
  assert.equal(data.runners[0].freeSlots, 7);
  // coding-capacity plus the ready order and the claim record: three reads, no per-card calls.
  assert.deepEqual(f.studio.requests.slice(before).map(req => req.path).sort(),
    ['/api/operator/claim-decisions', '/api/operator/coding-capacity', '/api/tasks/ready-queue']);

  const text = (await f.run(['queue'], { json: false })).stdout;
  assert.match(text, /^project agent-studio: limit 1 of 4 \(AGT-4740\); slots 1\/8 used, 7 free, 7 admissible; ready 4, claimable 2$/m);
  assert.match(text, /^runner kori-coding: 7 free of 8 \(1 used, 7 admissible\)$/m);
  assert.match(text, /^1 AGT-4745 claude-opus-5-5 high pending-completion @kori-coding: The current attempt owns pending completion\. \(x60\)$/m);
  assert.match(text, /^4 AGT-4760 claude-sonnet-5-5 low dependency: waits for AGT-4745$/m);
  assert.equal((await f.run(['why'], { json: false })).stdout, text, 'why without a key prints the queue');
});

test('claims shows claimed and refused decisions of one runner within the window', async t => {
  const f = await fixture(t);
  const { code, data } = await f.run(['claims', '--runner', 'kori-coding', '--since', '15m']);
  assert.equal(code, 0);
  const query = f.studio.requests.at(-1).query;
  assert.deepEqual(query, { runner: 'kori-coding', sinceSeconds: '900' });
  assert.deepEqual(data.decisions.map(item => `${item.kind} ${item.taskKey}`),
    ['starvation null', 'claimed AGT-4741', 'rejected AGT-4754', 'lease-refused AGT-4745']);
  const text = (await f.run(['claims', '--runner', 'kori-coding', '--since', '15m'], { json: false })).stdout;
  assert.match(text, /^23:59:53Z kori-coding lease-refused AGT-4745 x60 since 23:53:00Z completion-pending: The current attempt owns pending completion\.$/m);
  assert.match(text, /^23:58:00Z kori-coding claimed AGT-4741$/m);
  assert.match(text, /^23:55:00Z fleet starvation waiting=3 availableSlots=7: AGT-4745: completion-pending/m);
  assert.doesNotMatch(text, /other-coding/);
  assert.deepEqual((await f.run(['claims', '--card', 'AGT-4745'])).data.decisions.map(item => item.kind), ['starvation', 'lease-refused']);
  assert.equal((await f.run(['claims', '--since', 'soon'])).code, 2);
});

test('queue answers from capacity alone on a Studio without the claim decision route', async t => {
  const f = await fixture(t, { ...scenario(), decisions: null });
  const { code, data } = await f.run(['queue', '--project', 'agent-studio']);
  assert.equal(code, 0);
  assert.equal(data.claimDecisions, 'unavailable');
  assert.equal(data.cards[0].reason.class, 'pending-completion');
  assert.equal(data.cards[0].reason.runner, undefined);
  assert.equal(data.cards[2].reason.class, 'claimable');
  assert.equal((await f.run(['why', 'AGT-1', 'AGT-2'])).code, 2);
});

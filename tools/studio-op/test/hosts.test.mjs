// AGT-4781: hosts, host set, host reprobe and runner names, replaying 6 and 7 December 2026:
// kori-coding intermittently lost Claude acceptance, and the runner-01 coding gate was closed at
// 4.51 load per core after its threshold had been moved from 9.0 to 2.0 by SSH.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { fakeToken, startFakeStudio } from './fake-studio.mjs';

const KORI = 'runner_1f023d42aa18406fa6e6053976f07617';
const CODING = 'runner_0a1b2c3d4e5f60718293a4b5c6d7e8f9';
const REVIEW = 'runner_ffeeddccbbaa99887766554433221100';
const NOW = '2026-12-07T00:00:00Z';

function scenario({ registry = true } = {}) {
  const identity = (id, displayName, extra = {}) => ({ id, displayName, kind: 'service', registeredAt: '2026-11-01T00:00:00Z',
    lastSeenAt: '2026-12-06T23:59:50Z', runnerDaemonState: 'running', runnerProjectPreflights: [], ...extra });
  const acceptance = (cli, model, status, probedAt, detail = null) => ({ cli, model, status, detail, probedAt,
    advertisedAt: '2026-12-06T23:59:30Z', fresh: true });
  const role = (runnerId, name, kind, extra) => ({ runnerId, name, hostId: name.replace(/-(coding|review)$/, ''), kind,
    instanceId: `${name}:1`, runnerVersion: '1.0.0', registeredAt: '2026-12-06T08:00:00Z', lastSeenAt: '2026-12-06T23:59:40Z',
    centralClaimMaxLoadPerCore: null, acceptance: [], ...extra });
  return {
    clients: [
      { id: 'local-default', displayName: 'Owner', kind: 'human', registeredAt: '2026-01-01T00:00:00Z', runnerProjectPreflights: [] },
      identity(KORI, 'kori-coding', { runnerActiveSlots: 1, runnerDesiredMaxParallelism: 8 }),
      identity(CODING, 'agent-runner-01-coding', { runnerActiveSlots: 3, runnerDesiredMaxParallelism: 4 }),
      identity(REVIEW, 'agent-runner-01-review', { drainRequestedAt: '2026-12-06T22:00:00Z' }),
      identity('runner_00000000000000000000000000000001', 'old-runner', { kind: 'retired' }),
    ],
    capacity: { fleet: { project: null, totalSlots: 12, usedSlots: 4, freeSlots: 8,
      runners: [
        { runnerId: KORI, runnerName: 'kori-coding', totalSlots: 8, usedSlots: 1, freeSlots: 7, admissibleSlots: 7 },
        { runnerId: CODING, runnerName: 'agent-runner-01-coding', totalSlots: 4, usedSlots: 3, freeSlots: 1, admissibleSlots: 0 },
      ],
      allocations: [
        { runnerId: KORI, bootstrapSlots: 4, configuredSlots: 8, adoptedSlots: 8, state: 'adopted' },
        { runnerId: CODING, bootstrapSlots: 6, configuredSlots: 4, adoptedSlots: 4, state: 'adopted' },
      ], cards: [] }, projects: [], subscriptions: [] },
    registry: registry ? { observedAtUtc: NOW, runners: [
      role(KORI, 'kori-coding', 'coding', { activeSlots: 1, roleMaxParallelism: 4, registered: ['provider-auth:claude'],
        loadGate: { state: 'open', loadPerCore: 0.84, threshold: 9, thresholdSource: 'bootstrap', since: '2026-12-06T08:00:00Z',
          sustainedSeconds: 0, observedAt: '2026-12-06T23:59:40Z' },
        acceptance: [
          acceptance('claude', 'claude-opus-5-5', 'unavailable', '2026-12-06T23:41:00Z', 'The provider refused this model for the host login.'),
          acceptance('claude', 'claude-sonnet-5-5', 'ready', '2026-12-06T23:57:00Z'),
          acceptance('codex', 'gpt-5.5', 'ready', '2026-12-06T23:30:00Z'),
          acceptance('claude', 'claude-haiku-5-5', 'unknown', null, 'Model acceptance has not been checked for this login.'),
        ] }),
      role(CODING, 'agent-runner-01-coding', 'coding', { activeSlots: 3, roleMaxParallelism: 6,
        loadGate: { state: 'closed', loadPerCore: 4.51, threshold: 2, thresholdSource: 'bootstrap', since: '2026-12-06T23:12:00Z',
          sustainedSeconds: 2880, observedAt: '2026-12-06T23:59:40Z' },
        acceptance: [acceptance('claude', 'claude-opus-5-5', 'ready', '2026-12-06T23:50:00Z')] }),
      role(REVIEW, 'agent-runner-01-review', 'review', { activeSlots: 0, roleMaxParallelism: 2,
        loadGate: { state: null, loadPerCore: 1.2, threshold: null, thresholdSource: null, since: null, sustainedSeconds: null,
          observedAt: '2026-12-06T23:59:40Z' } }),
    ] } : null,
  };
}

async function fixture(t, hosts = scenario()) {
  const studio = await startFakeStudio({ hosts });
  const token = fakeToken();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-hosts-'));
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
  return { studio, hosts, run };
}

test('hosts lists every runner identity with slots, load gate and acceptance', async t => {
  const { run } = await fixture(t);
  const result = await run(['hosts']);
  assert.equal(result.code, 0, result.stderr);
  const runners = result.data.runners;
  assert.deepEqual(runners.map(runner => runner.name), ['agent-runner-01-coding', 'agent-runner-01-review', 'kori-coding']);
  const kori = runners.find(runner => runner.id === KORI);
  assert.equal(kori.kind, 'coding');
  assert.equal(kori.mode, 'admitting');
  assert.equal(kori.heartbeatAgeSeconds, 20);
  assert.deepEqual(kori.slots, { used: 1, configured: 8, bootstrap: 4, adopted: 8, state: 'adopted' });
  assert.equal(kori.loadGate.state, 'open');
  assert.equal(kori.loadGate.threshold, 9);
  assert.deepEqual(kori.acceptance.map(item => [item.cli, item.model, item.status, item.ageSeconds]),
    [['claude', 'claude-opus-5-5', 'unavailable', 1140], ['claude', 'claude-sonnet-5-5', 'ready', 180], ['codex', 'gpt-5.5', 'ready', 1800],
      ['claude', 'claude-haiku-5-5', 'unknown', null]]);
  const review = runners.find(runner => runner.id === REVIEW);
  assert.equal(review.kind, 'review');
  assert.equal(review.mode, 'drained');
  assert.deepEqual(review.slots, { used: 0, configured: 2, bootstrap: null, adopted: null, state: null });

  const text = (await run(['hosts'], { json: false })).stdout;
  assert.match(text, new RegExp(`^kori-coding ${KORI} coding, admitting, heartbeat 2026-12-06T23:59:40Z \\(20 s ago\\)$`, 'm'));
  assert.match(text, /^ {2}slots {6}1 used of 8 configured \(bootstrap 4, adopted 8\)$/m);
  assert.match(text, /^ {2}load gate {2}closed since 2026-12-06T23:12:00Z: 4\.51 per core, threshold 2\.00 \(bootstrap\)$/m);
  assert.match(text, /^ {2}accepts {4}claude\/claude-opus-5-5 unavailable, probed 19 min ago: The provider refused this model for the host login\.$/m);
  assert.match(text, /^ {13}claude\/claude-sonnet-5-5 ready, probed 3 min ago$/m);
  assert.match(text, /^ {13}claude: 1 model not probed yet \(claude-haiku-5-5\)$/m);
  assert.match(text, /^agent-runner-01-review \S+ review, drained since 2026-12-06T22:00:00Z/m);
  assert.match(text, /^ {2}load gate {2}not reported by this runner \(load 1\.20 per core, central threshold none\)$/m);
  assert.doesNotMatch(text, /old-runner|Owner/);
});

test('hosts still answers from a Studio without the hosts read', async t => {
  const { run } = await fixture(t, scenario({ registry: false }));
  const result = await run(['hosts'], { json: false });
  assert.equal(result.code, 0, result.stderr);
  assert.match(result.stdout, /^kori-coding runner_1f02\S+ coding, admitting, heartbeat 2026-12-06T23:59:50Z/m);
  assert.match(result.stdout, /Not shown: load gate and acceptance \(no \/api\/operator\/hosts on this Studio\)\./);
});

test('host set changes the central load threshold by runner name, and default clears it', async t => {
  const { studio, run } = await fixture(t);
  const set = await run(['host', 'set', 'kori-coding', '--load-threshold', '2.0']);
  assert.equal(set.code, 0, set.stderr);
  assert.equal(set.data.claimMaxLoadPerCore, 2);
  const put = studio.requests.filter(request => request.method === 'PUT');
  assert.deepEqual(put.map(request => [request.path, request.body]),
    [[`/api/clients/${KORI}/runner-capacity`, { claimMaxLoadPerCore: 2 }]]);

  // Until the daemon reports the new value, hosts says the central value is not adopted yet.
  const text = (await run(['hosts'], { json: false })).stdout;
  assert.match(text, /^ {2}load gate {2}open since 2026-12-06T08:00:00Z: 0\.84 per core, threshold 9\.00 \(bootstrap\); central 2\.00 not adopted yet$/m);

  const cleared = await run(['host', 'set', KORI, '--load-threshold', 'default'], { json: false });
  assert.equal(cleared.code, 0, cleared.stderr);
  assert.match(cleared.stdout, /no central load threshold; the runner uses its bootstrap RUNNER_CLAIM_MAX_LOAD_PER_CORE/);
  assert.deepEqual(studio.requests.filter(request => request.method === 'PUT').at(-1).body, { clearClaimMaxLoadPerCore: true });

  for (const value of ['0', '0.05', '101', 'high', '-1'])
    assert.equal((await run(['host', 'set', 'kori-coding', '--load-threshold', value])).code, 2, value);
  assert.equal((await run(['host', 'set', 'kori-coding'])).code, 2);
  assert.equal(studio.requests.filter(request => request.method === 'PUT').length, 2, 'refused values send nothing');
});

test('host set without the authority of the slots exits 4 and names it', async t => {
  const hosts = scenario();
  hosts.forbidCapacity = true;
  const { run } = await fixture(t, hosts);
  const result = await run(['host', 'set', 'kori-coding', '--load-threshold', '2'], { json: false });
  assert.equal(result.code, 4);
  assert.match(result.stderr, /authority of the runner's slots/);
});

test('host status, drain, resume and reprobe accept the runner name as well as the id', async t => {
  const { studio, run } = await fixture(t);
  for (const args of [['host', 'status', 'kori-coding'], ['host', 'drain', 'KORI-CODING'], ['host', 'resume', KORI],
    ['host', 'reprobe', 'kori-coding', '--cli', 'claude']]) {
    const result = await run(args);
    assert.equal(result.code, 0, `${args.join(' ')}: ${result.stdout}${result.stderr}`);
  }
  const paths = studio.requests.filter(request => request.path.startsWith(`/api/clients/${KORI}`))
    .map(request => `${request.method} ${request.path}`);
  assert.deepEqual(paths, [`GET /api/clients/${KORI}/drain-status`, `POST /api/clients/${KORI}/drain`,
    `POST /api/clients/${KORI}/resume`, `POST /api/clients/${KORI}/capabilities/reprobe`]);
  assert.deepEqual(studio.requests.at(-1).body, { capability: 'provider-auth:claude' });

  const refused = await run(['host', 'reprobe', 'kori-coding', '--capability', 'provider-auth:gemini']);
  assert.equal(refused.code, 2, refused.stdout);
  assert.equal((await run(['host', 'reprobe', 'kori-coding'])).code, 2);
  assert.equal((await run(['host', 'status', 'nobody'])).code, 5);
  assert.equal((await run(['host', 'status', 'old-runner'])).code, 5, 'a retired identity is not a runner to operate');
});

test('a name two identities share is refused with their ids', async t => {
  const hosts = scenario();
  hosts.clients.push({ ...hosts.clients[1], id: 'runner_99999999999999999999999999999999' });
  const { run } = await fixture(t, hosts);
  const result = await run(['host', 'drain', 'kori-coding'], { json: false });
  assert.equal(result.code, 2);
  assert.match(result.stderr, /runner_1f02\S+, runner_9{32}/);
});

// AGT-5478: a host on which several cards failed in the environment preparation.
test('hosts and host status show the pause of a host with its reason, end and failed cards', async t => {
  const hosts = scenario();
  hosts.clients.find(item => item.id === KORI).codingPause = { host: 'kori', state: 'paused', durationMinutes: 10,
    reason: '3 different cards failed in the environment preparation on kori within 30 minutes; last error: disk full.',
    startedAt: '2026-12-06T23:55:00Z', endsAt: '2026-12-07T00:05:00Z', testCard: null,
    cards: [{ taskKey: 'DEMO-1', failedAt: '2026-12-06T23:50:00Z', reason: 'disk full' }] };
  const { run } = await fixture(t, hosts);
  const data = await run(['hosts']);
  assert.equal(data.data.runners.find(runner => runner.id === KORI).mode, 'paused');
  const text = (await run(['hosts'], { json: false })).stdout;
  assert.match(text, new RegExp(`^kori-coding ${KORI} coding, paused since 2026-12-06T23:55:00Z, heartbeat`, 'm'));
  const status = (await run(['host', 'status', 'kori-coding'], { json: false })).stdout;
  for (const output of [text, status]) {
    assert.match(output, /^ {2}paused {5}no new coding work until 2026-12-07T00:05:00Z: 3 different cards failed/m);
    assert.match(output, /^ {13}DEMO-1 failed at 2026-12-06T23:50:00Z: disk full$/m);
  }
});

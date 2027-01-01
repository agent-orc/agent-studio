// AGT-4783: with --json every command writes exactly one JSON document to stdout, on success and on
// failure; notes and reasons go to stderr. On 6 December 2026 `create FILE --json` showed a compact
// document followed by a pretty-printed one, the operator could not parse it, reran the file and
// created a duplicate card. Each run below parses the whole stdout with a single JSON.parse.
// The continuous `watch --json` is the one stream: one JSON document per line (NDJSON).
import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { COMMANDS, main } from '../src/cli.mjs';
import { keyThumbprint, writePrivateFile } from '../src/login.mjs';
import { stopAgent } from '../src/agent.mjs';
import { boardStudio } from './board-studio.mjs';
import { routingStudio } from './routing-studio.mjs';
import { card, fakeToken, reviewProjection, startFakeStudio } from './fake-studio.mjs';
import { dossierRoutes } from './dossier-fake.mjs';
import { roleRoutes } from './roles-studio.mjs';
import { teamMemberStudio } from './team-members-studio.mjs';

const bin = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'studio-op.mjs');
const RUNNER = 'runner_0123456789abcdef0123456789abcdef';
const homes = [];
after(async () => {
  for (const home of homes) {
    await stopAgent(path.join(home, '.config', 'agent-studio'));
    fs.rmSync(home, { recursive: true, force: true });
  }
});

/** One JSON document: a single JSON.parse over the whole stdout. */
function single(label, { code, stdout }) {
  let document;
  try { document = JSON.parse(stdout); }
  catch (error) { assert.fail(`studio-op ${label} --json (exit ${code}) did not print exactly one JSON document: ${error.message}\n${stdout}`); }
  assert.equal(typeof document, 'object', label);
  assert.equal(document.ok === true, code === 0, `studio-op ${label}: ok is ${document.ok} at exit ${code}`);
  return document;
}

function makeHome(url, { token = fakeToken(), config = {} } = {}) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-json-'));
  homes.push(home);
  const folder = path.join(home, '.config', 'agent-studio');
  fs.mkdirSync(folder, { recursive: true, mode: 0o700 });
  fs.writeFileSync(path.join(folder, 'studio-op.json'), JSON.stringify({ url, ...config }));
  const tokenFile = path.join(home, 'credential');
  writePrivateFile(tokenFile, token);
  return { home, token, tokenFile, url };
}

/** Runs studio-op in this process with --json against `url`. */
async function inProcess(args, { home, tokenFile, url }) {
  let stdout = '';
  let stderr = '';
  const code = await main([...args, '--json', '--token-file', tokenFile], {
    home, env: { STUDIO_OP_URL: url }, stdout: { write: value => { stdout += value; } },
    stderr: { write: value => { stderr += value; } }, stdin: null,
  });
  return { code, stdout, stderr };
}

/** Runs the binary; `until` ends a resident command once its stdout holds the document. */
function spawned(args, home, { until = null } = {}) {
  const env = { PATH: process.env.PATH, HOME: home, USERPROFILE: home };
  if (process.env.SystemRoot) env.SystemRoot = process.env.SystemRoot;
  const child = spawn(process.execPath, [bin, ...args, '--json'], { env, windowsHide: true });
  let stdout = '';
  let stderr = '';
  child.stdout.on('data', chunk => {
    stdout += chunk;
    if (until?.(stdout)) child.kill();
  });
  child.stderr.on('data', chunk => { stderr += chunk; });
  // A resident signer may hand its streams to a helper, so a stopped one is done at its exit, not at stream close.
  return new Promise(resolve => child.on(until ? 'exit' : 'close', code => resolve({ code: until ? 0 : code, stdout, stderr })));
}

/** A Studio that answers one terminal sign-in with a session at the first poll. */
async function signInStudio(t) {
  const server = http.createServer((req, res) => {
    let text = '';
    req.on('data', chunk => { text += chunk; });
    req.on('end', () => {
      const body = text ? JSON.parse(text) : null;
      const send = (status, answer) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(answer)); };
      const url = `http://127.0.0.1:${server.address().port}`;
      if (req.method === 'POST' && req.url === '/api/auth/operator-sign-in')
        return send(200, { signInId: 'sign-in-1', userCode: 'WDJB-MJHT', verificationUri: `${url}/#/terminal-sign-in`,
          verificationUriComplete: `${url}/#/terminal-sign-in?code=WDJBMJHT`, pollHandle: fakeToken('osp'), interval: 1,
          expiresAt: new Date(Date.now() + 600_000).toISOString(), keyThumbprint: keyThumbprint(body.publicKey) });
      if (req.method === 'POST' && req.url === '/api/auth/operator-sign-in/poll') {
        const session = fakeToken('oas');
        return send(200, { status: 'session', interval: 1, token: session, operatorAgentId: 'opa_1', sessionId: session.split('.')[1],
          actor: 'operator-agent:opa_1/session:x', delegatedBy: 'human:owner', expiresAt: new Date(Date.now() + 3600_000).toISOString(),
          classes: ['project.testing'], keyThumbprint: 'thumb' });
      }
      if (req.method === 'GET' && req.url.startsWith('/api/operator/decisions')) return send(200, { events: [], cursor: '0' });
      if (req.method === 'GET' && req.url === '/api/watch-paths') return send(200, [{ name: 'Demo App', path: '/demo/app' }]);
      return send(404, { error: 'not-found' });
    });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); server.close(); });
  return `http://127.0.0.1:${server.address().port}`;
}

/** A Studio that refuses every request with 403 and a detailed answer, the way a role refusal reads. */
async function refusingStudio(t) {
  const server = http.createServer((req, res) => {
    req.resume();
    req.on('end', () => {
      res.writeHead(403, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'permission-denied', message: 'The operator role lacks this permission.', reason: 'role', detail: { path: req.url } }));
    });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); server.close(); });
  return `http://127.0.0.1:${server.address().port}`;
}

function hostsScenario() {
  return {
    clients: [{ id: RUNNER, displayName: 'demo-coding', kind: 'service', registeredAt: '2026-11-01T00:00:00Z',
      lastSeenAt: '2026-12-06T23:59:50Z', runnerDaemonState: 'running', runnerProjectPreflights: [], runnerActiveSlots: 1, runnerDesiredMaxParallelism: 2 }],
    capacity: { fleet: { project: null, totalSlots: 2, usedSlots: 1, freeSlots: 1, cards: [],
      runners: [{ runnerId: RUNNER, runnerName: 'demo-coding', totalSlots: 2, usedSlots: 1, freeSlots: 1, admissibleSlots: 1 }],
      allocations: [{ runnerId: RUNNER, bootstrapSlots: 2, configuredSlots: 2, adoptedSlots: 2, state: 'adopted' }] },
    projects: [{ project: 'Demo App', totalSlots: 2, usedSlots: 1, freeSlots: 1, cards: [] }], subscriptions: [] },
    registry: { observedAtUtc: '2026-12-07T00:00:00Z', runners: [{ runnerId: RUNNER, name: 'demo-coding', hostId: 'demo', kind: 'coding',
      instanceId: 'demo-coding:1', runnerVersion: '1.0.0', registeredAt: '2026-12-06T08:00:00Z', lastSeenAt: '2026-12-06T23:59:40Z',
      centralClaimMaxLoadPerCore: null, activeSlots: 1, roleMaxParallelism: 2, registered: ['provider-auth:claude'], acceptance: [],
      loadGate: { state: 'open', loadPerCore: 0.5, threshold: 9, thresholdSource: 'bootstrap', since: '2026-12-06T08:00:00Z',
        sustainedSeconds: 0, observedAt: '2026-12-06T23:59:40Z' } }] },
  };
}

function article(folder) {
  const file = path.join(folder, 'decision-notes.md');
  fs.writeFileSync(file, ['---', 'scope: project:PROJ-002', 'slug: decision-notes', 'title: "Decision notes"',
    'summary: Two cards wait for you.', 'kind: decision-brief', 'sources:', '  - card:AGT-3714', '---', '', '## Waiting', ''].join('\n'));
  return file;
}

/**
 * Every command once on its success path and once on a failure path. `studio` names the fake:
 * `board` (board-studio.mjs), `fake` (fake-studio.mjs), `drill`, `agent` or `login`.
 * The order matters within one fake: a preview precedes its apply, a move precedes the title repair.
 */
function cases({ prompt, file, article: articleFile }) {
  const page = path.join(path.dirname(prompt), 'page.html');
  fs.writeFileSync(page, '<h1>Page</h1>\n');
  const demo = ['--project', 'Demo App'];
  return {
    agent: { studio: 'agent', success: [], failure: ['extra'] },
    login: { studio: 'login', success: ['--no-qr'], failure: ['extra'] },
    'auth status': { studio: 'fake', success: [], failure: ['--config', path.join(os.tmpdir(), 'studio-op-json-absent.json')] },
    watch: { studio: 'board', success: ['--interval', '1', '--timeout', '1'], failure: ['extra'], stream: true },
    triage: { studio: 'fake', success: [], failure: ['--frobnicate'] },
    eject: { studio: 'fake', success: ['DEMO-4', '--project', 'Demo App'], failure: ['DEMO-4', '--frobnicate'] },
    continue: { studio: 'fake', success: ['DEMO-4', '--prompt-file', prompt, '--reason', 'Review finding'], failure: ['DEMO-404', '--prompt-file', prompt] },
    move: { studio: 'fake', success: ['DEMO-4', '5-human-review'], failure: ['DEMO-1', 'done'] },
    archive: { studio: 'fake', success: ['DEMO-10', '--reason', 'Never ran; superseded by DEMO-1.'], failure: ['DEMO-7'] },
    accept: { studio: 'board', success: ['DEMO-3'], failure: ['DEMO-404'] },
    title: { studio: 'fake', success: ['DEMO-4', 'Repaired title'], failure: ['DEMO-404', 'Repaired title'] },
    capacity: { studio: 'fake', success: [], failure: ['--frobnicate'] },
    backups: { studio: 'fake', success: [], failure: ['--frobnicate'] },
    security: { studio: 'fake', success: [], failure: ['--frobnicate'] },
    routing: { studio: 'fake', success: [], failure: ['--frobnicate'] },
    'routing drill': { studio: 'drill', success: ['--dry-run'], failure: ['--dry-run'], failing: true },
    // The scoped route preview creates preview-1, which routing receipt, apply, extend and undo below redeem.
    route: { studio: 'board', success: ['codex', 'new-model', 'low', 'DEMO-1', '--project', 'Demo', '--host', 'coding-runner', '--dry-run'], failure: ['codex'] },
    'routing set-step': { studio: 'routing', success: ['--step', 'aspect-code-quality', '--cli', 'codex', '--model', 'gpt-6-sol', '--thinking', 'high', '--project', 'Demo'], failure: ['--project', 'Demo'] },
    'routing changes': { studio: 'routing', success: ['--project', 'Demo'], failure: [] },
    'routing prefer': { studio: 'routing', success: ['claude', '--until', '2099-01-01T00:00Z', '--project', 'Demo'], failure: ['gemini', '--until', '80%'] },
    'prompt append': { studio: 'routing', success: ['DEMO-1', '--file', prompt], failure: ['DEMO-2', '--file', prompt] },
    'routing receipt': { studio: 'board', success: ['preview-1', '--project', 'Demo'], failure: ['preview-404', '--project', 'Demo'] },
    'routing apply': { studio: 'board', success: ['preview-1', '--project', 'Demo', '--approval', 'approval-1'], failure: ['preview-1', '--project', 'Demo'] },
    'routing extend': { studio: 'board', success: ['preview-1', '--project', 'Demo', '--attempt', 'review-1', '--approval', 'approval-1'], failure: ['preview-1', '--project', 'Demo'] },
    'routing undo': { studio: 'board', success: ['preview-1', '--project', 'Demo', '--approval', 'approval-1'], failure: ['preview-1', '--project', 'Demo'] },
    'role list': { studio: 'fake', success: [], failure: ['extra'] },
    ...Object.fromEntries(['activate', 'pause', 'resume', 'deactivate', 'set'].map(command => {
      const args = ['cost-controller', ...(command === 'set' ? ['signalThreshold=35'] : [])];
      return [`role ${command}`, { studio: 'fake', success: [...args, '--wait'], failure: args }];
    })),
    ...Object.fromEntries(Object.entries({
      list: ['--project', 'Agent Studio'],
      show: ['@quality-agt'],
      create: ['--role', 'quality-lead', '--project', 'Website'],
      rename: ['@quality-agt', '--name', 'Quality lead'],
      pause: ['@quality-agt'],
      resume: ['@quality-agt'],
      retire: ['@quality-agt'],
      memory: ['@quality-agt'],
      'memory forget': ['@quality-agt', 'N-1', '--reason', 'Superseded'],
      'memory promote': ['@quality-agt', 'N-2'],
      decisions: ['@quality-agt'],
      log: ['@quality-agt'],
    }).map(([command, success]) => [`member ${command}`, { studio: 'team-member', success, failure: ['--frobnicate'] }])),
    'post-merge lift-stop': { studio: 'fake', success: ['--project', 'Demo App', '--reason', 'Envelope gone on the host', '--approval', 'approval-1'], failure: ['--project', 'Demo App', '--reason', 'Envelope gone on the host'] },
    'post-merge run-again': { studio: 'fake', success: ['--project', 'Demo App', '--reason', 'Measure again'], failure: ['--project', 'Demo App'] },
    preflight: { studio: 'fake', success: ['restart'], failure: ['reboot'] },
    'deploy integration-switch-window': { studio: 'fake', success: ['--until', '2026-12-10T00:00:00Z'], failure: [] },
    'deploy plan': { studio: 'fake', success: ['--target-version', '1.2.3'], failure: [] },
    hosts: { studio: 'fake', success: [], failure: ['extra'] },
    'host drain': { studio: 'fake', success: ['demo-coding'], failure: ['nobody'] },
    'host status': { studio: 'fake', success: ['demo-coding'], failure: ['nobody'] },
    'host resume': { studio: 'fake', success: ['demo-coding'], failure: ['nobody'] },
    'host set': { studio: 'fake', success: ['demo-coding', '--load-threshold', '4'], failure: ['demo-coding'] },
    'host reprobe': { studio: 'fake', success: ['demo-coding', '--capability', 'provider-auth:claude'], failure: ['demo-coding', '--capability', 'provider-auth:none'] },
    log: { studio: 'fake', success: ['--project', 'Demo App'], failure: ['--project', 'Demo App', '--frobnicate'] },
    'log append': { studio: 'fake', success: ['--project', 'Demo App', '--kind', 'did', '--text', 'Moved DEMO-4.', '--card', 'DEMO-4'], failure: ['--project', 'Demo App', '--kind', 'guessed', '--text', 'x'] },
    'magazine publish': { studio: 'fake', success: [articleFile], failure: [articleFile, '--scope', 'project:FOREIGN'] },
    // AGT-4768: goals and the goals a Dossier serves.
    'goal list': { studio: 'fake', success: ['--project', 'Demo App'], failure: ['--project', 'Demo App', '--type', 'banana'] },
    'goal show': { studio: 'fake', success: ['DEMO-G1'], failure: ['DEMO-G404'] },
    'goal new': { studio: 'fake', success: ['--project', 'Demo App', '--type', 'outcome', '--title', 'Docs are current', '--owner', 'documentation-editor'],
      failure: ['--project', 'Demo App', '--type', 'outcome', '--title', 'Docs are current', '--owner', 'documentation-editor', '--rank', '3'] },
    'goal set': { studio: 'fake', success: ['DEMO-G3', '--measure', 'Median start under a minute'], failure: ['DEMO-G404', '--title', 'Gone'] },
    'goal move': { studio: 'fake', success: ['DEMO-G3', '--to', 'achieved', '--reason', 'Target met'], failure: ['DEMO-G3', '--to', 'closed'] },
    'goal continue': { studio: 'fake', success: ['DEMO-G2', '--check', 'restore test age', '--frequency', 'weekly', '--threshold', 'under 30 days',
      '--consequence', 'Plan a restore drill', '--rank', '9', '--reason', 'Keep it held'], failure: ['DEMO-G1', '--rank', '9'] },
    'goal milestone add': { studio: 'fake', success: ['DEMO-G3', '--title', 'Review', '--due', '2027-01-01', '--criterion', 'Proof'],
      failure: ['DEMO-G3', '--title', 'Review'] },
    'goal milestone edit': { studio: 'fake', success: ['DEMO-G3', 'M1', '--criterion', 'C1=Reviewed proof'],
      failure: ['DEMO-G3', 'M1', '--criterion', 'Missing id'] },
    'goal milestone check': { studio: 'fake', success: ['DEMO-G3', 'M1', 'C1', '--done', 'true', '--evidence-ref', 'review:1'],
      failure: ['DEMO-G3', 'M1', 'C1', '--done', 'maybe'] },
    'goal milestone move': { studio: 'fake', success: ['DEMO-G3', 'M1', '--to-due', '2027-01-02', '--reason', 'Review extended'],
      failure: ['DEMO-G3', 'M1', '--to-due', '2027-01-02'] },
    'goal milestone reach': { studio: 'fake', success: ['DEMO-G3', 'M1'], failure: ['DEMO-G404', 'M1'] },
    'goal milestone miss': { studio: 'fake', success: ['DEMO-G3', 'M2', '--reason', 'Late'], failure: ['DEMO-G3', 'M2'] },
    'goal journal add': { studio: 'fake', success: ['DEMO-G3', '--text', 'Paused the deploy cards.', '--ref', 'DEMO-12'],
      failure: ['DEMO-G3'] },
    snap: { studio: 'board', success: [], failure: ['--frobnicate'] },
    card: { studio: 'board', success: ['DEMO-1'], failure: ['DEMO-404'] },
    ready: { studio: 'board', success: [], failure: ['--project'] },
    deps: { studio: 'board', success: ['ready'], failure: ['--frobnicate'] },
    top: { studio: 'board', success: ['DEMO-1'], failure: ['DEMO-404'] },
    reoffer: { studio: 'board', success: ['DEMO-1'], failure: ['DEMO-404'] },
    reroute: { studio: 'board', success: ['claude', 'new-model', 'high', 'DEMO-1', '--project', 'Demo'], failure: ['gpt', 'new-model', 'high', 'DEMO-1'] },
    depends: { studio: 'board', success: ['DEMO-1', 'DEMO-3'], failure: ['DEMO-404', 'DEMO-3'] },
    'accept-with-reason': { studio: 'board', success: ['DEMO-4', 'A code-free delivery accepted by the authorized owner.'], failure: ['DEMO-404', 'A code-free delivery accepted by the authorized owner.'] },
    create: { studio: 'board', success: [file], failure: ['--project', 'Demo'] },
    quota: { studio: 'board', success: [], failure: ['--frobnicate'] },
    queue: { studio: 'fake', success: [], failure: ['extra'] },
    claims: { studio: 'fake', success: [], failure: ['--since', 'soon'] },
    why: { studio: 'board', success: ['DEMO-1'], failure: ['DEMO-1', 'DEMO-2'] },
    get: { studio: 'board', success: ['api/echo'], failure: ['/api/tasks/DEMO-404'] },
    post: { studio: 'board', success: ['/api/echo', '{"value":1}'], failure: ['/api/echo', '{"value":'] },
    put: { studio: 'board', success: ['/api/tasks/DEMO-1/model', '{"model":"one"}'], failure: ['/api/tasks/DEMO-404/model', '{"model":"one"}'] },
    attempts: { studio: 'fake', success: ['DEMO-4'], failure: ['DEMO-404'] },
    brief: { studio: 'fake', success: ['DEMO-4', '--file', prompt], failure: ['DEMO-404'] },
    'short-version': { studio: 'fake', success: ['DEMO-4', 'Read the receipt.'], failure: [] },
    summary: { studio: 'fake', success: ['DEMO-4', 'Holds the review finding.'], failure: ['DEMO-4'] },
    park: { studio: 'fake', success: ['DEMO-4', '--reason', 'Wait for the release window.'], failure: ['DEMO-4'] },
    unpark: { studio: 'fake', success: ['DEMO-4'], failure: ['DEMO-404'] },
    improvement: { studio: 'fake', success: ['DEMO-4', '--loss', 'coding.build', '--target', '20'], failure: ['DEMO-4', '--loss', 'coding.unknown', '--target', '20'] },
    exclusive: { studio: 'fake', success: ['DEMO-4', 'on', '--reason', 'Migration touches every module.'], failure: ['DEMO-4', 'on'] },
    delete: { studio: 'fake', success: ['DEMO-12', '--yes'], failure: ['DEMO-12'] },
    // AGT-4761: the Dossier commands against test/dossier-fake.mjs.
    'doc new': { studio: 'fake', success: [...demo, '--title', 'JSON draft'], failure: [...demo, '--title', 'X', '--area', 'nowhere'] },
    'doc publish': { studio: 'fake', success: [page, ...demo, '--new', '--title', 'JSON page'], failure: [page, ...demo, '--id', 'missing'] },
    'doc set': { studio: 'fake', success: ['seeded', ...demo, '--area', 'token-economy'], failure: ['seeded', ...demo, '--title', 'X', '--revision', 'stale'] },
    'doc move': { studio: 'fake', success: ['seeded', ...demo, '--to', 'decided', '--reason', 'Accepted.'], failure: ['seeded', ...demo, '--to', 'decided'] },
    // CH-8: deletes the Draft `doc new` created above; the seeded Dossier is no Draft and is refused with not-draft.
    'doc delete': { studio: 'fake', success: ['json-draft', ...demo], failure: ['seeded', ...demo] },
    'doc decide': { studio: 'fake', success: ['seeded', 'D1', ...demo, '--option', 'A'], failure: ['seeded'] },
    'doc confirm-assumed': { studio: 'fake', success: ['seeded', ...demo, '--all'], failure: ['missing', ...demo] },
    'doc list': { studio: 'fake', success: demo, failure: ['extra'] },
    'doc show': { studio: 'fake', success: ['seeded', ...demo], failure: ['missing', ...demo] },
    'doc board': { studio: 'fake', success: demo, failure: ['extra'] },
  };
}

test('every command prints exactly one JSON document on its success and failure path', { timeout: 120_000 }, async t => {
  const board = await boardStudio(t);
  const routing = await routingStudio(t);
  const teamMember = await teamMemberStudio(t);
  const studio = await startFakeStudio({
    cards: {
      'DEMO-1': { card: card('DEMO-1'), projection: reviewProjection() },
      'DEMO-4': { card: card('DEMO-4', { state: '2-ready' }) },
      'DEMO-7': { card: card('DEMO-7', { state: '0-backlog' }) },
      'DEMO-10': { card: card('DEMO-10', { state: '0-backlog' }) },
      'DEMO-12': { card: card('DEMO-12', { state: '0-backlog' }) },
    },
    hosts: hostsScenario(),
    roles: roleRoutes(),
    dispatch: { now: '2026-12-07T00:00:00Z', ready: [], capacity: hostsScenario().capacity, decisions: [] },
    dossiers: dossierRoutes([{ project: 'Demo App', id: 'seeded', key: 'DEMO-W1', title: 'Seeded', status: 'decision-pending',
      decisionEntries: [{ id: 'D1', status: 'open' }, { id: 'D2', status: 'assumed', assumedOption: 'A' }] }]),
  });
  t.after(() => studio.close());
  const fake = makeHome(studio.url);
  const folder = path.join(fake.home, 'input');
  fs.mkdirSync(folder);
  const prompt = path.join(folder, 'prompt.md');
  fs.writeFileSync(prompt, 'Address the review finding.\n');
  const file = path.join(folder, 'cards.json');
  fs.writeFileSync(file, JSON.stringify([{ id: 'one', title: 'One', project: 'Demo' }, { id: 'two', title: 'Two', project: 'Demo', dependsOn: ['one'] }]));
  const table = cases({ prompt, file, article: article(folder) });
  assert.deepEqual(Object.keys(table).sort(), Object.keys(COMMANDS).sort(), 'the table names every command');

  const drill = { passed: true, dryRun: true, shortStepReservePoints: 10, cases: [], missingEquivalence: [] };
  const run = async (name, args, row) => {
    const argv = [...name.split(' '), ...args];
    if (row.studio === 'board') return board.run(argv);
    if (row.studio === 'routing') return routing.run(argv);
    if (row.studio === 'fake') return inProcess(argv, fake);
    if (row.studio === 'team-member') return teamMember.run(argv.slice(1));
    if (row.studio === 'drill') {
      const answer = args === row.failure && row.failing ? { ...drill, passed: false } : drill;
      t.mock.method(globalThis, 'fetch', async () => Response.json(answer));
      try { return await inProcess(argv, makeHome('http://127.0.0.1')); } finally { t.mock.restoreAll(); }
    }
    if (row.studio === 'agent') {
      const { home } = makeHome('http://127.0.0.1');
      return spawned(argv, home, { until: args.length ? null : text => text.endsWith('}\n') });
    }
    const { home } = makeHome(await signInStudio(t), { config: { hardwareDeviceKeys: { win32: false, darwin: false, linux: false } } });
    return spawned(argv, home);
  };

  // Every command runs; the test reports every command that broke the rule, not only the first.
  const problems = [];
  for (const [name, row] of Object.entries(table)) {
    const check = async (args, expected) => {
      const value = await run(name, args, row);
      try {
        if (row.stream && expected) {
          assert.equal(value.code, 0, value.stderr);
          for (const line of value.stdout.split('\n').filter(Boolean)) JSON.parse(line);
          return;
        }
        const document = single(`${name} ${args.join(' ')}`, value);
        assert.equal(document.ok, expected, `${value.stdout}${value.stderr}`);
        assert.equal(document.command, name);
      } catch (error) { problems.push(`${name} ${expected ? 'success' : 'failure'}: ${error.message}`); }
    };
    await check(row.success, true);
    await check(row.failure, false);
  }
  assert.deepEqual(problems, []);
});

// A refusal with a detailed answer: the reason goes to stderr as text, never as a second JSON document.
test('a refused request prints one JSON document for every networked command', { timeout: 60_000 }, async t => {
  const refusing = makeHome(await refusingStudio(t));
  const folder = path.join(refusing.home, 'input');
  fs.mkdirSync(folder);
  const prompt = path.join(folder, 'prompt.md');
  fs.writeFileSync(prompt, 'Address the review finding.\n');
  const file = path.join(folder, 'cards.json');
  fs.writeFileSync(file, JSON.stringify([{ id: 'one', title: 'One', project: 'Demo' }]));
  const table = cases({ prompt, file, article: article(folder) });
  for (const [name, row] of Object.entries(table)) {
    if (['agent', 'login', 'drill'].includes(row.studio)) continue;
    const value = await inProcess([...name.split(' '), ...row.success], refusing);
    const document = single(`${name} (refused)`, value);
    if (name === 'auth status') continue;
    assert.equal(document.ok, false, `${name}: ${value.stdout}`);
    assert.doesNotMatch(value.stderr, /^\s*[{[]/m, `${name} writes no JSON to stderr: ${value.stderr}`);
  }
});

// The incident of 6 December 2026: Studio created the card, its answer named no key (AGT-4742), and
// create FILE --json printed the error body as a compact document before the pretty-printed one.
test('create FILE --json with a create answer that names no key prints one document and text on stderr', async t => {
  const server = http.createServer((req, res) => {
    req.resume();
    req.on('end', () => {
      const send = (status, answer) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(answer)); };
      if (req.method === 'GET' && req.url === '/api/watch-paths') return send(200, [{ name: 'Demo', path: '/resolved/demo' }]);
      if (req.method === 'GET' && req.url === '/api/tasks/grouped') return send(200, {});
      if (req.method === 'POST' && req.url === '/api/tasks/') return send(200, { routing: null });
      return send(404, { error: 'not-found' });
    });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); server.close(); });
  const studio = makeHome(`http://127.0.0.1:${server.address().port}`);
  const file = path.join(studio.home, 'cards.json');
  fs.writeFileSync(file, JSON.stringify([{ id: 'brief', title: 'Brief', project: 'Demo' }]));
  const failed = await inProcess(['create', file], studio);
  const document = single('create FILE', failed);
  assert.equal(document.error, 'created-key-missing');
  assert.deepEqual(document.answer, { routing: null });
  assert.match(failed.stderr, /could not be read/);
  assert.doesNotMatch(failed.stderr, /[{}]/, 'stderr carries no JSON document');
});

test('--version, the help and a command --help are one JSON document with --json', async () => {
  const home = makeHome('http://127.0.0.1');
  for (const [args, expected] of [[['--version'], { ok: true, command: 'version', version: '1.0.0' }], [['help'], null], [[], null],
    [['--help'], null], [['card', '--help'], { ok: true, command: 'card', summary: COMMANDS.card.summary }]]) {
    const value = await inProcess(args, home);
    const document = single(args.join(' ') || '(no command)', value);
    if (expected) assert.deepEqual(document, expected);
    else assert.match(document.help, /^studio-op 1\.0\.0: operate Agent Studio/);
  }
});

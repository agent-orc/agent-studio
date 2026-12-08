#!/usr/bin/env node
// Load driver for the API stall measurement (AGT-3369).
//
// Runs against an API booted on a workspace from generate-workspace.mjs and
// keeps three kinds of pressure on it for the given duration:
//   - board readers: the grouped board, the flat task list and card details,
//     like several open Studio tabs;
//   - board writers: cards moved between backlog and ready, which invalidate
//     the task index and the board snapshot;
//   - agent churn: commits on agent worktrees of the code repository and
//     appended run logs on a few cards, which wake the git and file
//     watchers.
// A probe requests /healthz every 250 ms. Its latency is what a user sees as
// "backend offline": the summary counts probes slower than 5 seconds.
//
// `--shape production` (AGT-4797) adds the traffic of runner-01 on 7 December
// 2026 on a workspace from `generate-workspace.mjs --shape production`:
//   - four runners that send a capability heartbeat with host telemetry every
//     15 s and claim work every 5 s (each heartbeat rewrites the runner's
//     telemetry file);
//   - coding-capacity reads every 5 s, which build the overlap comparison set;
//   - history readers: detail, runs and timeline of completed cards, whose
//     attempts live in the archive shards, and the orchestrator log;
//   - agents appending to the multi-MB timelines of the cards in flight.
//
// Usage:
//   node scripts/api-stall-load/drive.mjs --base-url http://127.0.0.1:5199 --workspace <root>
//        --out <dir> [--duration-seconds 1800] [--readers 6] [--shape production]

import { execFileSync } from 'node:child_process';
import { appendFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const args = (() => {
  const a = { durationSeconds: 1800, readers: 6, shape: 'stall' };
  const argv = process.argv.slice(2);
  for (let i = 0; i < argv.length; i++) {
    if (argv[i] === '--base-url') a.baseUrl = argv[++i];
    else if (argv[i] === '--workspace') a.workspace = argv[++i];
    else if (argv[i] === '--out') a.out = argv[++i];
    else if (argv[i] === '--duration-seconds') a.durationSeconds = Number(argv[++i]);
    else if (argv[i] === '--readers') a.readers = Number(argv[++i]);
    else if (argv[i] === '--shape') a.shape = argv[++i];
  }
  if (!a.baseUrl || !a.workspace || !a.out) {
    console.error('usage: drive.mjs --base-url <url> --workspace <root> --out <dir>');
    process.exit(2);
  }
  return a;
})();

const PROJECT = 'Load Project';
const STALL_MS = 5000;
const projectDir = join(args.workspace, 'projects', 'load-project');
const codeRepo = join(args.workspace, 'code');
mkdirSync(args.out, { recursive: true });
const probeCsv = join(args.out, 'probe.csv');
writeFileSync(probeCsv, 'utc,latency_ms,status\n');

const deadline = Date.now() + args.durationSeconds * 1000;
const running = () => Date.now() < deadline;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const stats = { requests: 0, errors: 0, byRoute: {} };

async function call(route, url, init = {}, timeoutMs = 120_000) {
  const started = performance.now();
  let status = 0;
  let body = '';
  try {
    const res = await fetch(args.baseUrl + url, { ...init, signal: AbortSignal.timeout(timeoutMs) });
    status = res.status;
    const bytes = await res.arrayBuffer();
    if (status >= 400) body = Buffer.from(bytes).toString('utf8', 0, Math.min(bytes.byteLength, 300));
  } catch (error) {
    status = -1;
    body = String(error?.name ?? error);
  }
  const ms = performance.now() - started;
  const r = (stats.byRoute[route] ??= { count: 0, errors: 0, totalMs: 0, maxMs: 0 });
  r.count++;
  r.totalMs += ms;
  r.maxMs = Math.max(r.maxMs, ms);
  stats.requests++;
  if (status < 200 || status >= 400) {
    r.errors++;
    stats.errors++;
    r.firstError ??= `${status} ${body}`;
  }
  return { status, ms };
}

const byState = JSON.parse(readFileSync(join(projectDir, 'id', 'by-state.json'), 'utf8'));
const keyOf = (rel) => rel.split('/')[1];
const backlog = byState['0-backlog'].map(keyOf);
// Cards whose run logs grow during the run, like cards with a live agent.
const churnCards = byState['6-completed'].slice(0, 4).map(keyOf);
const boardKeys = Object.entries(byState).filter(([s]) => s !== '7-archive').flatMap(([, v]) => v.map(keyOf));
const pick = (list) => list[Math.floor(Math.random() * list.length)];
// Routes take the job id (task.json `id`), which the generator derives from the card number.
const jobIdOf = (key) => `load-card-${key.split('-')[1]}`;
// The generated workspace registers one project, which the API numbers PROJ-001.
const PROJECT_ID = 'PROJ-001';
const CLIENT_ID = 'stall-load';
const RUNNERS = ['load-runner-1', 'load-runner-2', 'load-runner-3', 'load-runner-4'];
const production = args.shape === 'production';
const keysIn = (...states) => states.flatMap((state) => (byState[state] ?? []).map(keyOf));
const completedKeys = keysIn('6-completed', '5-human-review');
const inFlightKeys = keysIn('3-progress', '4-auto-review');
const projectQuery = `project=${encodeURIComponent(PROJECT)}`;
const json = (method, body, clientId) => ({
  method,
  headers: { 'content-type': 'application/json', ...(clientId ? { 'x-client-id': clientId } : {}) },
  body: JSON.stringify(body),
});

async function probe() {
  const probes = [];
  while (running()) {
    const { status, ms } = await call('healthz', '/healthz', {}, 600_000);
    probes.push(ms);
    appendFileSync(probeCsv, `${new Date().toISOString()},${ms.toFixed(1)},${status}\n`);
    await sleep(250);
  }
  return probes;
}

async function reader(id) {
  const routes = [
    ['grouped', () => '/api/tasks/grouped'],
    ['flat', () => '/api/tasks/'],
    ['detail', () => `/api/v1/projects/${PROJECT_ID}/tasks/${jobIdOf(pick(boardKeys))}`],
  ];
  let i = id;
  while (running()) {
    const [route, url] = routes[i++ % routes.length];
    await call(route, url());
    await sleep(500 + Math.random() * 500);
  }
}

async function writer() {
  while (running()) {
    const key = pick(backlog);
    const body = (targetState) => ({
      method: 'POST',
      headers: { 'content-type': 'application/json', 'x-client-id': CLIENT_ID },
      body: JSON.stringify({ targetState, runIntent: 'revoke' }),
    });
    await call('move', `/api/v1/projects/${PROJECT_ID}/tasks/${jobIdOf(key)}/move`, body('2-ready'));
    await sleep(1500);
    await call('move', `/api/v1/projects/${PROJECT_ID}/tasks/${jobIdOf(key)}/move`, body('0-backlog'));
    await sleep(1500);
  }
}

function git(cwd, ...gitArgs) {
  return execFileSync('git', gitArgs, { cwd, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true }).toString();
}

async function agentChurn() {
  const worktrees = [];
  for (let i = 0; i < 4; i++) {
    const path = join(args.workspace, 'agent-worktrees', `agent-${i}`);
    if (!existsSync(path)) git(codeRepo, 'worktree', 'add', '--quiet', '-B', `runner/load/agent-${i}`, path, 'develop');
    worktrees.push(path);
  }
  let n = 0;
  while (running()) {
    const wt = worktrees[n % worktrees.length];
    writeFileSync(join(wt, 'stall-load.txt'), `change ${n}\n`);
    try {
      git(wt, 'add', 'stall-load.txt');
      git(wt, '-c', 'user.name=Stall Load', '-c', 'user.email=stall-load@example.invalid', 'commit', '--quiet', '-m', `load change ${n}`);
    } catch {
      stats.errors++;
    }
    for (const key of churnCards) {
      const bucket = String(Math.floor(Number(key.split('-')[1]) / 1000)).padStart(3, '0');
      appendFileSync(join(projectDir, 'tasks', bucket, key, 'logs', 'run-0.jsonl'),
        JSON.stringify({ ts: new Date().toISOString(), kind: 'assistant_text', text: `churn ${n}` }) + '\n');
    }
    n++;
    await sleep(5000);
  }
}

function telemetry(at, activeSlots) {
  return {
    cpuPercent: 35 + Math.random() * 30, load1: 6.2, load5: 6.0, load15: 5.7, memoryUsedBytes: 24e9, memoryTotalBytes: 64e9,
    swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0, cpuStealPercent: 0, ioWaitPercent: 1.2, cpuCores: 16, activeSlots,
    taskServerConnectionStatus: 'connected', ...at,
  };
}

/**
 * One remote runner: a capability heartbeat with host telemetry every 15 s
 * and a claim every 5 s, like the runners on runner-01. Both append to the
 * runner's telemetry series, which the API reads and rewrites whole.
 */
async function runner(runnerId, index) {
  const instanceId = `${runnerId}-instance`;
  await call('runner-register', `/api/v1/runners/${runnerId}`, json('PUT', {
    name: runnerId, hostId: `load-host-${index}`, instanceId, runnerVersion: '1.0.0', protocolVersion: 2,
    capabilities: ['coding-executor'],
  }));
  await call('client-register', '/api/clients/register', json('POST', { displayName: runnerId }));
  let generation = 1;
  let n = 0;
  await sleep(index * 1200);
  while (running()) {
    if (n++ % 3 === 0) {
      const observedAt = new Date().toISOString();
      await call('runner-capabilities', `/api/v1/runners/${runnerId}/capabilities`, json('POST', {
        runnerId, instanceId, schemaVersion: 2, advertisedAt: observedAt, freshForSeconds: 180, generation: generation++,
        capabilities: [
          { key: 'coding-executor', category: 'runner', status: 'ready' },
          { key: 'cli-execution:claude', category: 'cli', status: 'ready' },
          { key: 'toolchain:dotnet', category: 'toolchain', status: 'ready' },
        ],
        telemetry: telemetry({ observedAt }, 2),
      }));
    }
    await sleep(1000);
    await call('runner-claim', '/api/runner/claim', json('POST', {
      runnerId, runnerName: runnerId, hostname: `load-host-${index}`, pid: 4000 + index, backendName: 'load',
      bootstrapMaxParallelism: 2, availableSlots: 1, activeSlots: 1,
      telemetry: telemetry({ timestamp: new Date().toISOString() }, 1),
    }, runnerId));
    await sleep(4000);
  }
}

/** Coding-capacity reads, as Operations and the fleet operator issue them. */
async function capacityReader() {
  while (running()) {
    await call('coding-capacity', '/api/operator/coding-capacity');
    await sleep(5000);
  }
}

/**
 * Reads whose answer comes from archived attempt history and long logs:
 * detail, runs and timeline of completed cards, the timeline of cards in
 * flight, and the project's orchestrator log.
 */
async function historyReader(id) {
  const routes = [
    ['history-detail', () => `/api/v1/projects/${PROJECT_ID}/tasks/${jobIdOf(pick(completedKeys))}`],
    ['history-runs', () => `/api/tasks/${jobIdOf(pick(completedKeys))}/runs?${projectQuery}`],
    ['history-timeline', () => `/api/tasks/${jobIdOf(pick(completedKeys))}/timeline?${projectQuery}`],
    ['inflight-timeline', () => `/api/tasks/${jobIdOf(pick(inFlightKeys))}/timeline?${projectQuery}`],
    ['orchestrator-log', () => `/api/runner/${encodeURIComponent(PROJECT)}/orchestrator-log`],
  ];
  let i = id;
  while (running()) {
    const [route, url] = routes[i++ % routes.length];
    await call(route, url());
    await sleep(400 + Math.random() * 400);
  }
}

/** Agents of the cards in flight append to their long timelines. */
async function inFlightAgents() {
  let n = 0;
  while (running()) {
    for (const key of inFlightKeys.slice(0, 20)) {
      const bucket = String(Math.floor(Number(key.split('-')[1]) / 1000)).padStart(3, '0');
      appendFileSync(join(projectDir, 'tasks', bucket, key, 'logs', 'timeline.jsonl'), JSON.stringify({
        ts: new Date().toISOString(), kind: 'agent_progress', actor: 'agent', summary: `${key} progress ${n}`,
      }) + '\n');
    }
    n++;
    await sleep(3000);
  }
}

function percentile(sorted, p) {
  if (sorted.length === 0) return 0;
  return sorted[Math.min(sorted.length - 1, Math.floor((p / 100) * sorted.length))];
}

// Mutations need a registered client identity.
await call('register', '/api/clients/register', {
  method: 'POST',
  headers: { 'content-type': 'application/json' },
  body: JSON.stringify({ displayName: 'Stall Load' }),
});

const [probes] = await Promise.all([
  probe(),
  ...Array.from({ length: args.readers }, (_, i) => reader(i)),
  writer(),
  agentChurn(),
  ...(production
    ? [...RUNNERS.map((id, i) => runner(id, i)), capacityReader(), historyReader(0), historyReader(2), inFlightAgents()]
    : []),
]);
const sorted = [...probes].sort((a, b) => a - b);
const summary = {
  durationSeconds: args.durationSeconds,
  shape: args.shape,
  probes: probes.length,
  probeP50Ms: Math.round(percentile(sorted, 50)),
  probeP99Ms: Math.round(percentile(sorted, 99)),
  probeMaxMs: Math.round(sorted.at(-1) ?? 0),
  probesOver5s: probes.filter((ms) => ms > STALL_MS).length,
  requests: stats.requests,
  errors: stats.errors,
  routes: Object.fromEntries(Object.entries(stats.byRoute).map(([k, v]) => [k, {
    count: v.count, errors: v.errors, meanMs: Math.round(v.totalMs / Math.max(1, v.count)), maxMs: Math.round(v.maxMs),
    ...(v.firstError ? { firstError: v.firstError } : {}),
  }])),
};
writeFileSync(join(args.out, 'drive-summary.json'), JSON.stringify(summary, null, 2) + '\n');
console.log(JSON.stringify(summary));

#!/usr/bin/env node
// Response times of the three operator writes under load (AGT-5691).
//
// Runs against an API booted on a workspace from `generate-workspace.mjs
// --shape card-writes`. Three operators work at the same time, one write every
// 1.5 s each: accept a card in Human Review, mark a card for attention, and
// continue a card in Human Review. During the whole run other cards change
// (titles, lane order, lanes, and task.json files edited beside the API),
// two runners ask for work, two readers load the board and develop advances,
// so the task index and the Git facts keep changing.
//
// Writes card-writes.json: median, 95th percentile and stage times of each
// operation. Totals are client times. Stages come from the
// `task-operation-timing` lines of the API log, which the API writes for every
// request above 30 ms; a request without a line counts as zero in each stage.
//
// Usage:
//   node scripts/api-stall-load/card-writes.mjs --base-url <url> --workspace <root>
//        --log <api.log> --out <file.json> [--samples 40]

import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const args = Object.fromEntries(process.argv.slice(2).join('\n').split(/\n?--/).filter(Boolean).map((pair) => pair.split('\n')));
const baseUrl = args['base-url'];
const { workspace, log, out } = args;
const samples = Number(args.samples ?? 40);
if (!baseUrl || !workspace || !log || !out) {
  console.error('usage: card-writes.mjs --base-url <url> --workspace <root> --log <api.log> --out <file.json> [--samples 40]');
  process.exit(2);
}

const PROJECT = 'Load Project';
const query = `project=${encodeURIComponent(PROJECT)}`;
const projectDir = join(workspace, 'projects', 'load-project');
const repo = join(workspace, 'code');
const byState = JSON.parse(readFileSync(join(projectDir, 'id', 'by-state.json'), 'utf8'));
const cards = (state) => byState[state].map((rel) => ({ rel, id: `load-card-${rel.split('-')[1]}` }));
const review = cards('5-human-review');
if (review.length < samples * 2 + 1) throw new Error(`${review.length} review cards are too few for ${samples} samples`);
const accepted = review.slice(0, samples);
const continued = review.slice(samples, samples * 2);
const marked = review.slice(samples * 2);
const [backlog, completed] = ['0-backlog', '6-completed'].map(cards);

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const background = { requests: 0, errors: {} };
let measuring = true;

async function send(method, path, body, client = 'local-default') {
  const started = performance.now();
  const response = await fetch(baseUrl + path, {
    method, headers: { 'content-type': 'application/json', 'x-client-id': client },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  return { ms: performance.now() - started, status: response.status, text };
}

async function other(name, ...request) {
  const { status, text } = await send(...request);
  background.requests++;
  if (status >= 400) (background.errors[name] ??= { count: 0, first: `${status} ${text.slice(0, 200)}` }).count++;
}

async function every(ms, action) {
  for (let i = 0; measuring; i++) {
    const next = performance.now() + ms;
    await action(i);
    await sleep(Math.max(0, next - performance.now()));
  }
}

async function measure(name, targets, request) {
  const times = [];
  for (const card of targets) {
    const next = performance.now() + 1500;
    const { ms, status, text } = await send(...request(card));
    if (status >= 300) throw new Error(`${name} ${card.id}: ${status} ${text.slice(0, 500)}`);
    times.push(ms);
    await sleep(Math.max(0, next - performance.now()));
  }
  return times;
}

const git = (...gitArgs) => execFileSync('git', gitArgs, { cwd: repo, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true }).toString().trim();

const load = [
  () => every(800, (i) => other('title', 'PUT', `/api/tasks/${completed[(i * 7) % completed.length].id}/title?${query}`, { title: `Load card, title ${i}` })),
  () => every(2500, (i) => other('reorder', 'POST', '/api/tasks/reorder', { jobs: [0, 1, 2].map((n) => ({ jobId: backlog[(i + 2 - n) % 60].id })) })),
  () => every(2000, (i) => other('move', 'POST', `/api/tasks/${backlog[60 + (i >> 1) % 60].id}/move?${query}`, { targetState: i % 2 ? '0-backlog' : '1-preparation' })),
  () => every(1000, (i) => {
    // A change beside the API, which the index learns from the file watcher.
    const path = join(projectDir, 'tasks', completed.at(-1 - i % 20).rel, 'task.json');
    writeFileSync(path, JSON.stringify({ ...JSON.parse(readFileSync(path, 'utf8')), lastProgressAt: new Date().toISOString() }, null, 2));
  }),
  () => every(10_000, (i) => {
    const tip = git('commit-tree', 'develop^{tree}', '-p', 'develop', '-m', `load: advance ${i}`);
    git('update-ref', 'refs/heads/develop', tip);
    git('push', '--quiet', 'origin', 'develop');
  }),
  ...[0, 1].map(() => () => every(1000, () => other('board', 'GET', '/api/tasks/grouped'))),
  ...[1, 2].map((n) => () => every(2500, () => other('claim', 'POST', '/api/runner/claim', {
    runnerId: `load-runner-${n}`, runnerName: `load-runner-${n}`, hostname: `load-host-${n}`, pid: 4000 + n,
    backendName: 'load', bootstrapMaxParallelism: 2, availableSlots: 1, activeSlots: 1,
  }, `load-runner-${n}`))),
];

const percentile = (values, p) => [...values].sort((a, b) => a - b)[Math.ceil(values.length * p) - 1] ?? 0;
const round = (value) => Math.round(value * 10) / 10;

for (const name of ['Load Operator', 'load-runner-1', 'load-runner-2']) await send('POST', '/api/clients/register', { displayName: name });
// One write of each kind outside the sample: code that is not compiled yet and the first Git reads.
const move = (card) => ['POST', `/api/tasks/${card.id}/move?${query}`, { targetState: '6-completed' }];
const mark = (card) => ['POST', `/api/tasks/${card.id}/attention?${query}`, {}];
const next = (card) => ['POST', `/api/tasks/${card.id}/continue?${query}`, { prompt: 'Check the wording of the summary.', mode: 'extend' }];
const spare = marked.splice(0, 2);
for (const request of [move(spare[0]), mark(marked[0]), next(spare[1])]) {
  const { status, text } = await send(...request);
  if (status >= 300) throw new Error(`warm-up ${request[1]}: ${status} ${text.slice(0, 500)}`);
}

const logStart = readFileSync(log).length;
const others = load.map((run) => run());
await sleep(3000);
const loops = await Promise.all([
  measure('move', accepted, move),
  measure('attention', Array.from({ length: samples }, (_, i) => marked[i % marked.length]), mark),
  measure('continue', continued, next),
]);
measuring = false;
await Promise.all(others);
await sleep(1000);

const timing = readFileSync(log).subarray(logStart).toString('utf8').split('\n').filter((line) => line.includes('task-operation-timing '));
const targets = { move: accepted, attention: marked, continue: continued };
const operations = Object.entries(targets).map(([name, list], index) => {
  const ids = new Set(list.map((card) => card.id));
  const stages = {};
  let lines = 0;
  for (const line of timing) {
    const id = line.match(/path=\/api\/tasks\/([^/\s?"]+)\/(\w+)/);
    const at = line.indexOf('breakdown=');
    if (!id || id[2] !== name || !ids.has(id[1]) || at < 0) continue;
    const trace = JSON.parse(line.slice(at + 'breakdown='.length).replace(/^"|"$/g, '').replaceAll('\\"', '"'));
    lines++;
    for (const [stage, value] of Object.entries({ ...trace.stages, git: { ms: trace.gitMs ?? 0 } })) (stages[stage] ??= []).push(value.ms);
  }
  const times = loops[index];
  return {
    name, samples: times.length, medianMs: round(percentile(times, 0.5)), p95Ms: round(percentile(times, 0.95)), maxMs: round(Math.max(...times)),
    timingLines: lines,
    stages: Object.fromEntries(Object.entries(stages).map(([stage, values]) => {
      const all = [...values, ...Array(Math.max(0, times.length - values.length)).fill(0)];
      return [stage, { medianMs: round(percentile(all, 0.5)), p95Ms: round(percentile(all, 0.95)) }];
    }).sort((a, b) => b[1].p95Ms - a[1].p95Ms)),
  };
});
writeFileSync(out, JSON.stringify({ cards: Object.values(byState).flat().length, humanReview: review.length, background, operations }, null, 2) + '\n');
for (const op of operations) console.log(`${op.name}: median ${op.medianMs} ms, p95 ${op.p95Ms} ms, max ${op.maxMs} ms (${op.samples})`);
console.log(JSON.stringify(background));

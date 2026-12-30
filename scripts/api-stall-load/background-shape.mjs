#!/usr/bin/env node
// Generated project for the measurement of background log readers (AGT-5681).
//
// One project whose timelines and older message days do not fit in the caches
// that hold them parsed: cards in the lane proportions of the production shape
// (production-shape.mjs) plus a few escalated ones, a week of timeline entries
// per card, and two weeks of message bus days, because the bus keeps the newest
// seven days in memory. Each completed or archived card is a delivery that a
// commit on `develop` contains and a gate verified, so the integration readers
// treat it like a real one.
//
// The data is invented and deterministic, except that times count back from
// the start of the run: the readers under test look at the last days.
//
// Usage:
//   node scripts/api-stall-load/background-shape.mjs --root <dir> [--cards 400]
//        [--timeline-kb 40] [--bus-day-mb 3]
// Prints the timeline bytes, from which caller-measurement.sh sets the budget.

import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, rmSync, utimesSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { PRODUCTION, productionLane } from './production-shape.mjs';

const args = { cards: 400, 'timeline-kb': 40, 'bus-day-mb': 3 };
for (let i = 2; i < process.argv.length; i += 2) {
  const name = process.argv[i].replace(/^--/, '');
  args[name] = name === 'root' ? resolve(process.argv[i + 1]) : Number(process.argv[i + 1]);
}
if (!args.root || existsSync(args.root)) {
  console.error('usage: background-shape.mjs --root <new dir> [--cards n] [--timeline-kb n] [--bus-day-mb n]');
  process.exit(2);
}

const PROJECT = 'Load Project';
const DAY = 86_400_000;
const HOUR = 3_600_000;
const NOW = Date.now();
const iso = (ms) => new Date(ms).toISOString();
const projectDir = join(args.root, 'projects', 'load-project');
const code = join(args.root, 'code');

function write(path, body, writtenAt) {
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, typeof body === 'string' ? body : JSON.stringify(body, null, 2) + '\n');
  if (writtenAt) utimesSync(path, new Date(writtenAt), new Date(writtenAt));
}
const git = (cwd, args, input) => execFileSync('git', args, { cwd, input, maxBuffer: 1 << 28, stdio: ['pipe', 'pipe', 'inherit'], windowsHide: true }).toString().trim();
const identify = (cwd) => {
  git(cwd, ['config', 'user.name', 'Stall Load']);
  git(cwd, ['config', 'user.email', 'stall-load@example.invalid']);
};

// The production lanes at this card count, then the escalated cards in place of backlog cards.
const scale = args.cards / PRODUCTION.cards;
const lanes = Object.fromEntries(Object.entries(PRODUCTION.lanes)
  .map(([lane, count]) => [lane, Math.max(1, Math.round(count * scale))]));
const escalated = Math.max(1, Math.round(args.cards / 100));
const laneOf = (index) => {
  const lane = productionLane(index, Math.round(PRODUCTION.board * scale), lanes);
  return lane === '0-backlog' && index % Math.round(lanes['0-backlog'] / escalated) === 0 ? '5e-escalated' : lane;
};
const isDone = (lane) => lane === '6-completed' || lane === '7-archive';
const laneByCard = Array.from({ length: args.cards }, (_, index) => laneOf(index));

// The code repository: one commit on develop per delivered card.
const remotes = join(args.root, '.remote');
mkdirSync(remotes, { recursive: true });
execFileSync('git', ['init', '--quiet', '--bare', '--initial-branch', 'develop', join(remotes, 'code.git')], { windowsHide: true });
execFileSync('git', ['clone', '--quiet', join(remotes, 'code.git'), code], { stdio: 'ignore', windowsHide: true });
identify(code);
let stream = '';
const data = (text) => `data ${Buffer.byteLength(text)}\n${text}\n`;
const who = (ms) => `Stall Load <stall-load@example.invalid> ${Math.floor(ms / 1000)} +0000`;
const deliveredAt = (n) => NOW - 7 * DAY + (n / args.cards) * 6.5 * DAY;
stream += `commit refs/heads/develop\nmark :1\ncommitter ${who(NOW - 8 * DAY)}\n${data('Initial commit')}`
  + `M 100644 inline README.md\n${data('# Load project\n')}`;
laneByCard.forEach((lane, index) => {
  if (!isDone(lane)) return;
  stream += `commit refs/heads/develop\nmark :${index + 2}\ncommitter ${who(deliveredAt(index + 1))}\n`
    + `${data(`LOAD-${index + 1}: Load card ${index + 1}`)}M 100644 inline src/card-${index + 1}.txt\n${data(`card ${index + 1}\n`)}`;
});
const marks = join(args.root, 'marks');
git(code, ['fast-import', '--quiet', `--export-marks=${marks}`], stream);
const shas = new Map(readFileSync(marks, 'utf8').trim().split('\n')
  .map((line) => line.split(' ')).map(([mark, sha]) => [Number(mark.slice(1)) - 1, sha]));
rmSync(marks);
git(code, ['checkout', '--quiet', 'develop']);
git(code, ['push', '--quiet', '-u', 'origin', 'develop']);

const byState = {};
const byKey = {};
let timelineBytes = 0;
laneByCard.forEach((lane, index) => {
  const n = index + 1;
  const key = `LOAD-${n}`;
  const rel = `${String(Math.floor(n / 1000)).padStart(3, '0')}/${key}`;
  const dir = join(projectDir, 'tasks', rel);
  (byState[lane] ??= []).push(rel);
  byKey[key] = rel;
  const done = isDone(lane);
  const end = deliveredAt(n);
  const created = end - 8 * HOUR;
  const run = `run-${n}`;
  const sha = shas.get(n);
  write(join(dir, 'task.json'), {
    id: `load-card-${n}`, key, title: `Load card ${n}: synthetic work item`, state: lane, order: n * 10,
    createdAt: iso(created), enteredLaneAt: iso(end), lastProgressAt: iso(end), agent: 'claude', cliType: 'claude',
    ownerClientId: 'local-default', model: 'claude-opus-4-8', thinkingLevel: 'medium', kind: 'task', mode: 'coding',
    taskType: n % 3 === 0 ? 'bug' : 'feature', tags: ['load', `area-${n % 7}`],
    ...(done ? {
      commits: [{ sha, shortSha: sha.slice(0, 7), message: `${key}: Load card ${n}`, branch: 'develop', runAttemptId: run,
        resultSha: sha, deliveryGeneration: 1, filesChanged: 1, files: [`src/card-${n}.txt`], at: iso(end - HOUR) }],
    } : {}),
  });
  write(join(dir, 'prompt.md'), `# Load card ${n}\n\nSynthetic card for the background reader measurement.\n`);
  const step = (stepId, kind, at) => ({ stepId, kind, status: 2, startedAt: iso(at), completedAt: iso(at + 60_000), durationMs: 60_000 });
  write(join(dir, 'pipeline-execution.json'), {
    pipelineId: 'standard-task-pipeline', pipelineVersion: 1, jobId: `load-card-${n}`, project: PROJECT, startedAt: iso(created),
    steps: [step('core-agent-run', 1, created + HOUR), ...(done ? [{ ...step('post-integrate-merge', 2, end - HOUR), verdict: 'merged' }] : [])],
  });
  if (done) write(join(dir, 'integration-verification.json'), {
    version: 1, state: 'integrated-verified', sha, integrationBranch: 'develop', deliveryShas: [sha], evidence: 'gate-receipt',
    gateVerdict: 'Ok', reason: 'The gate passed on the merged tree.', recordedAtUtc: iso(end - HOUR),
  });

  const row = (at, kind, summary, details) => JSON.stringify({ ts: iso(at), kind, actor: 'system', summary, ...(details ? { details } : {}) }) + '\n';
  const move = (at, from, to, cause) => row(at, 'lane_changed', `${from} to ${to}`, { from, to, ...(cause ? { cause } : {}) });
  const head = row(created, 'prompt_created', `Task created: Load card ${n}`)
    + (lane === '0-backlog' ? '' : move(created + 60_000, '0-backlog', '2-ready') + move(created + HOUR, '2-ready', '3-progress')
      + row(created + HOUR, 'agent_run_started', 'claude CLI start'));
  const tail = (['4-auto-review', '5-human-review', '5e-escalated'].includes(lane) || done
    ? row(end - 3 * HOUR, 'agent_run_finished', 'claude run finished') + move(end - 3 * HOUR, '3-progress', '4-auto-review', 'delivered') : '')
    + (lane === '5e-escalated' ? move(end, '4-auto-review', '5e-escalated', 'escalated') : '')
    + (lane === '5-human-review' || done ? move(end - 2 * HOUR, '4-auto-review', '5-human-review') : '')
    + (done ? row(end - HOUR, 'integration_started', 'Integration started', { stage: 'acceptance' })
      + row(end - HOUR + 60_000, 'integration_succeeded', 'Integrated into develop', { resultSha: sha })
      + move(end - HOUR / 2, '5-human-review', '6-completed', 'accepted') : '')
    + (lane === '7-archive' ? move(end, '6-completed', '7-archive') : '');
  let body = head;
  for (let i = 0; body.length + tail.length < args['timeline-kb'] * 1024; i++)
    body += row(created + HOUR + i * 20_000, 'agent_progress',
      `${key} step ${i}: synthetic timeline entry of a card, padded to a realistic line length.`);
  body += tail;
  timelineBytes += body.length;
  write(join(dir, 'logs', 'timeline.jsonl'), body, end);
});
write(join(projectDir, 'id', 'by-state.json'), byState);
write(join(projectDir, 'id', 'by-key.json'), byKey);

// Message bus: 14 days, of which the store keeps the newest seven in memory.
let busBytes = 0;
for (let back = 13; back >= 0; back--) {
  const day = iso(NOW - back * DAY).slice(0, 10);
  const start = Date.parse(`${day}T00:00:00.000Z`);
  const rows = [];
  for (let i = 0, bytes = 0; bytes < args['bus-day-mb'] * 1024 * 1024; i++) {
    const usage = i % 20 === 0;
    const at = Math.min(start + i * 3_000, NOW);
    rows.push(JSON.stringify({
      schemaVersion: 1, id: `${at.toString(16).padStart(12, '0')}${String(i).padStart(20, '0')}`, createdAt: iso(at),
      participantId: 'agent:claude', role: 'evidence', kind: usage ? 'token-usage' : 'status', severity: 'Info',
      project: PROJECT, jobId: `load-card-${1 + (i % args.cards)}`, runId: `run-${1 + (i % args.cards)}`, topic: 'agent-run',
      summary: usage ? 'claude tokens' : `Step ${i} of a synthetic run, padded to the length of a common status message of an agent.`,
      ...(usage ? { tokens: { input: 1000, output: 200, model: 'claude-opus-4-8' }, tags: ['token-usage'] } : {}),
    }));
    bytes += rows.at(-1).length + 1;
  }
  busBytes += rows.reduce((sum, line) => sum + line.length + 1, 0);
  write(join(args.root, 'logs', 'bus', PROJECT, `${day}.jsonl`), rows.join('\n') + '\n', start + DAY - 1000 > NOW ? NOW : start + DAY - 1000);
}

write(join(args.root, 'project-settings.json'), {
  [PROJECT]: { AutoCommit: false, AutoPushStrategy: 'off', RunnerMode: 'manual', MaxParallelism: 1, IntegrationBranch: 'develop',
    IntegrationStrategy: 'direct-merge', 'dispatch.mode': 'live' },
});
write(join(args.root, 'gitconfig'), '');
git(args.root, ['init', '--quiet', '--initial-branch', 'main']);
identify(args.root);
write(join(args.root, '.gitignore'), '/code/\n/.remote/\n/agent-worktrees/\n/home/\n/config/\n/.metadata/\n/logs/\n/.runtime/\n/gitconfig\n');
git(args.root, ['add', '-A']);
git(args.root, ['commit', '--quiet', '-m', 'Synthetic background workspace']);
execFileSync('git', ['init', '--quiet', '--bare', '--initial-branch', 'main', join(remotes, 'workspace.git')], { windowsHide: true });
git(args.root, ['remote', 'add', 'origin', join(remotes, 'workspace.git')]);
git(args.root, ['push', '--quiet', '-u', 'origin', 'main']);
console.log(JSON.stringify({ cards: args.cards, lanes: Object.fromEntries(Object.entries(byState).map(([lane, list]) => [lane, list.length])),
  timelineBytes, busDays: 14, busBytes }));

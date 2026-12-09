// Production-shaped state for the API memory load test (AGT-4797).
//
// On 7 December 2026 the API on runner-01 allocated 1.1 to 1.75 GiB/s and ran
// a gen2 collection about every 5 s. The AGT-4744 synthetic workspace showed
// none of it: its cards were small, it had no attempt archive, no runner
// telemetry, no shadow orchestration and short logs. generate-workspace.mjs
// calls these writers for `--shape production`, so the data the allocation
// sites of that day read exists at its measured size:
//
//   task.json            about 15 KB per card as written (production: 45 MB over
//                        3,778 cards), most of it lane provenance, like
//                        long-lived cards
//   attempt archive      28 daily and 706 hourly shards, sized for 208 MB (196 MB
//                        as written), the largest 31 MB; a completed card's
//                        history spans one to twelve shards and its current
//                        run and review point into the archive (the state
//                        after terminal-lane compaction)
//   review subjects      one digest-addressed subject per card with a current
//                        review, resolved on every projection read
//   host telemetry       48 hours of 15-second samples per runner
//   shadow orchestration ReviewReport in shadow with compared occurrences
//   logs                 multi-MB timeline logs on the cards in flight and an
//                        orchestrator log of a few MB
//
// The data is invented and deterministic apart from telemetry timestamps,
// which must lie within the last 48 hours to be kept.

import { createHash } from 'node:crypto';
import { closeSync, mkdirSync, openSync, statSync, writeFileSync, writeSync } from 'node:fs';
import { dirname, join } from 'node:path';

export const PRODUCTION = {
  cards: 4000,
  board: 2000,
  // About 40 cards in flight and 30 Ready, as on runner-01.
  lanes: { '2-ready': 30, '3-progress': 25, '4-auto-review': 15, '5-human-review': 60, '1-preparation': 20, '0-backlog': 600 },
  taskJsonBytes: 12_000,
  hourlyShards: 706,
  dailyShards: 28,
  archiveBytes: 208_000_000,
  largeShards: [32_000_000, 24_000_000, 16_000_000, 12_000_000, 8_000_000],
  runners: ['load-runner-1', 'load-runner-2', 'load-runner-3', 'load-runner-4'],
  timelineBytes: 3_000_000,
  orchestratorLogBytes: 4_000_000,
  shadowOccurrences: 400,
};

const REPOSITORY_ID = 'PROJ-001';

/** A seeded generator, so two runs of the generator write the same workspace. */
export function seeded(seed) {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let t = state;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

/**
 * Lane per card index for the production preset: the named lanes first, the
 * rest of the board completed, everything past the board archived.
 */
export function productionLane(index, board, lanes = PRODUCTION.lanes) {
  let seen = 0;
  for (const [lane, count] of Object.entries(lanes)) {
    seen += count;
    if (index < seen) return lane;
  }
  return index < board ? '6-completed' : '7-archive';
}

/**
 * Lane provenance up to the target size: the card cycles through Ready,
 * Progress and review before it reaches its lane, which is what makes long
 * lived production cards about 12 KB.
 */
export function provenance(n, state, targetBytes, iso) {
  const cycle = ['2-ready', '3-progress', '4-auto-review', '5-human-review'];
  const transitions = [];
  let bytes = 0;
  for (let i = 0; bytes < targetBytes; i++) {
    const entry = {
      lane: cycle[i % cycle.length],
      atUtc: iso(n * 11 + 20 + i * 3),
      branchTip: createHash('sha1').update(`tip-${n}-${i}`).digest('hex'),
      workBranchHead: createHash('sha1').update(`head-${n}-${i}`).digest('hex'),
    };
    transitions.push(entry);
    bytes += JSON.stringify(entry).length + 8;
  }
  transitions.push({ lane: state, atUtc: iso(n * 11 + 90) });
  return { branch: `runner/load/LOAD-${n}`, base: 'develop', transitions };
}

function writeJson(path, value) {
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, JSON.stringify(value));
}

/**
 * Writes the attempt archive into <root>/.metadata. Port of the AGT-4793
 * benchmark (backend.Tests/Features/Review/AttemptArchiveCardCacheBenchmarkTests.cs): shard
 * sizes follow the measured total and the five largest files; a card starts
 * in a shard picked by shard weight and continues in the following shards.
 * Every card with archived history gets its current run and review pointed at
 * its newest archived attempt and a review subject stored by digest.
 */
export function writeAttemptArchive(root, keys, shape = PRODUCTION) {
  const random = seeded(4797);
  const metadata = join(root, '.metadata');
  mkdirSync(metadata, { recursive: true });
  const shardCount = shape.hourlyShards + shape.dailyShards;
  const pad2 = (v) => String(v).padStart(2, '0');
  const day = (d) => `${d.getUTCFullYear()}-${pad2(d.getUTCMonth() + 1)}-${pad2(d.getUTCDate())}`;
  const names = [];
  for (let d = 0; d < shape.dailyShards; d++)
    names.push(`attempt-authority.archive-${day(new Date(Date.UTC(2026, 9, 1 + d)))}.json`);
  for (let h = 0; h < shape.hourlyShards; h++) {
    const at = new Date(Date.UTC(2026, 10, 1) + h * 90 * 60_000);
    names.push(`attempt-authority.archive-${day(at)}-${pad2(at.getUTCHours())}.json`);
  }

  const large = shape.largeShards;
  const even = Math.floor((shape.archiveBytes - large.reduce((s, x) => s + x, 0)) / (shardCount - large.length));
  const budgets = new Array(shardCount).fill(even);
  const largeAt = [120, 310, 480, 600, 690].map((i) => shape.dailyShards + i);
  large.forEach((bytes, i) => { budgets[largeAt[i]] = bytes; });
  const weightSum = budgets.reduce((s, x) => s + x, 0);

  const cardsIn = Array.from({ length: shardCount }, () => []);
  const spans = [];
  for (let k = 0; k < keys.length; k++) {
    const p = random();
    const span = p < 0.5 ? 1 : p < 0.8 ? 2 + Math.floor(random() * 2) : p < 0.95 ? 4 + Math.floor(random() * 3) : 7 + Math.floor(random() * 6);
    let pick = random() * weightSum;
    let start = 0;
    while (start < shardCount - 1 && pick >= budgets[start]) pick -= budgets[start++];
    start = Math.min(start, shardCount - span);
    for (let s = start; s < start + span; s++) cardsIn[s].push(k);
    spans.push(span);
  }

  const currentRun = {};
  const currentReview = {};
  let written = 0;
  let largest = 0;
  for (let shard = 0; shard < shardCount; shard++) {
    const cards = cardsIn[shard];
    const pad = Math.max(0, Math.floor(budgets[shard] / Math.max(1, cards.length * 2)) - 900);
    const at = new Date(Date.UTC(2026, 9, 1) + shard * 3_600_000);
    const path = join(metadata, names[shard]);
    const fd = openSync(path, 'w');
    const out = (text) => writeSync(fd, text);
    out(`{"schemaVersion":2,"archivedAt":"${at.toISOString()}","runAttempts":[`);
    cards.forEach((card, i) => {
      const id = `run_${shard}_${card}`;
      out((i ? ',' : '') + JSON.stringify(run(keys[card], id, at, pad)));
      currentRun[keys[card]] = id;
    });
    out('],"reviewAttempts":[');
    cards.forEach((card, i) => {
      const id = `review_${shard}_${card}`;
      out((i ? ',' : '') + JSON.stringify(review(keys[card], id, `run_${shard}_${card}`, at, pad)));
      currentReview[keys[card]] = id;
    });
    out(']}');
    closeSync(fd);
    const length = statSync(path).size;
    written += length;
    largest = Math.max(largest, length);
  }

  // Review subjects: digest-addressed files the live authority resolves on
  // every projection read of the card.
  const currentSubject = {};
  for (const key of keys) {
    const body = JSON.stringify({
      subjectId: `subject-${key}`,
      repositoryId: REPOSITORY_ID,
      expectedResultSha: createHash('sha1').update(`result-${key}`).digest('hex'),
      sourceRunAttemptId: currentRun[key] ?? '',
      taskRequirementsHash: createHash('sha256').update(`requirements-${key}`).digest('hex'),
      reviewPolicyHash: createHash('sha256').update('policy').digest('hex'),
      evidenceDigestInputs: Array.from({ length: 12 }, (_, i) => createHash('sha256').update(`${key}-${i}`).digest('hex')),
      resultRef: `refs/heads/runner/load/${key}`,
      codingHostId: 'load-runner-1',
      createdAt: new Date(Date.UTC(2026, 10, 20)).toISOString(),
    });
    const digest = createHash('sha256').update(body).digest('hex');
    writeFileSync(join(mkdirOnce(join(metadata, 'attempt-authority.subjects')), `${digest}.json`), body);
    currentSubject[key] = { digest, subjectId: '' };
  }

  writeJson(join(metadata, 'attempt-authority.json'), {
    schemaVersion: 7,
    authorityEpoch: 1,
    lastCompactedAt: new Date(Date.UTC(2026, 11, 7, 12)).toISOString(),
    runAttempts: [],
    reviewAttempts: [],
    currentRunByTask: currentRun,
    currentReviewByTask: currentReview,
    currentSubjectByTask: currentSubject,
  });
  const sorted = [...spans].sort((a, b) => a - b);
  return {
    shards: shardCount,
    archiveMb: Math.round(written / 1e6),
    largestMb: Math.round(largest / 1e6),
    keys: keys.length,
    shardsPerKey: { p50: sorted[Math.floor(sorted.length / 2)], p95: sorted[Math.floor(sorted.length * 0.95)], max: sorted.at(-1) },
  };
}

const made = new Set();
function mkdirOnce(dir) {
  if (!made.has(dir)) { mkdirSync(dir, { recursive: true }); made.add(dir); }
  return dir;
}

function run(key, id, at, pad) {
  return {
    attemptId: id, taskKey: key, repositoryId: REPOSITORY_ID, state: 2, lastFence: 3, authorityEpoch: 1,
    createdAt: at.toISOString(), terminalAt: new Date(at.getTime() + 40 * 60_000).toISOString(),
    resultSha: 'a'.repeat(40), terminalOutcome: 'done', terminalReason: 'Run settled by the remote runner.',
    evidenceDigests: ['a', 'b', 'c', 'd'].map((c) => c.repeat(64)),
    idempotencyKeys: padding(id, pad),
  };
}

function review(key, id, runId, at, pad) {
  return {
    attemptId: id, taskKey: key, repositoryId: REPOSITORY_ID, sourceRunAttemptId: runId, state: 2, lastFence: 2,
    authorityEpoch: 1, createdAt: new Date(at.getTime() + 45 * 60_000).toISOString(),
    terminalAt: new Date(at.getTime() + 70 * 60_000).toISOString(), terminalReason: 'Review settled.',
    idempotencyKeys: padding(id, pad),
  };
}

/** Idempotency keys are the field that makes real archived records large. */
function padding(id, bytes) {
  return Array.from({ length: Math.floor(bytes / 80) },
    (_, i) => `lease-renew:${id}:${String(i).padStart(6, '0')}:0123456789abcdef0123456789abcdef0123456789`);
}

/**
 * 48 hours of 15-second telemetry per runner, ending now, under the client
 * id the claim and capability heartbeats append to.
 */
export function writeHostTelemetry(root, runners = PRODUCTION.runners, now = Date.now()) {
  const step = 15_000;
  const count = (48 * 3_600_000) / step - 40; // leave room for heartbeats in the next ten minutes
  for (const runner of runners) {
    const points = [];
    for (let i = count; i > 0; i--) {
      points.push({
        timestamp: new Date(now - i * step).toISOString(), cpuPercent: 40 + (i % 50), load1: 6.5, load5: 6.1, load15: 5.8,
        memoryUsedBytes: 24e9, memoryTotalBytes: 64e9, swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0,
        cpuStealPercent: 0, ioWaitPercent: 1.5, cpuCores: 16, activeSlots: 2, taskServerConnectionStatus: 'connected',
        taskServerConnectionConsecutiveFailures: 0,
      });
    }
    writeJson(join(root, 'telemetry', `${runner}.json`), points);
  }
  return { runners: runners.length, samplesPerRunner: count };
}

/**
 * ReviewReport in shadow with occurrences that hold both receipts. The
 * recovery pass of MonolithOrchestrationRecoveryService compares each of them
 * every 30 seconds, and each comparison reads the whole rollout file.
 */
export function writeShadowOrchestration(root, keys, occurrences = PRODUCTION.shadowOccurrences) {
  const outcomes = {};
  const compared = [];
  const dir = join(root, '.orchestration-occurrences');
  mkdirSync(dir, { recursive: true });
  for (let i = 0; i < occurrences; i++) {
    const runId = `orch_${createHash('md5').update(`shadow-${i}`).digest('hex')}`;
    const createdAt = new Date(Date.UTC(2026, 10, 1) + i * 600_000).toISOString();
    const key = keys[i % keys.length];
    const receipt = (decider) => ({
      occurrence: runId, trigger: 'review-report', inputsDigest: createHash('sha256').update(runId).digest('hex'),
      action: 'AcceptAndIntegrate', reason: 'review passed', decider, recordedAt: createdAt,
    });
    writeJson(join(dir, `${runId}.json`), {
      run: {
        runId, projectId: REPOSITORY_ID, taskId: key, definitionVersion: 1, status: 'completed', currentStage: 0,
        payloadJson: JSON.stringify({ taskKey: key, verdict: 'pass' }), reissueAttempts: 0, createdAt, updatedAt: createdAt,
        completedAt: createdAt,
      },
      idempotencyKey: `review-report:${key}:${i}`, expectedSourceState: '4-auto-review',
      authorityAttemptId: `review_${i}`, authorityFence: 1, authorityEpoch: 1, claimable: false,
      profile: 'ReviewReport', shadow: true, creationSequence: i + 1,
      monolithReceipt: receipt('orchestration-decisions:monolith'), engineReceipt: receipt('orchestration-decisions:engine'),
    });
    outcomes[runId] = { createdAt, creationSequence: i + 1, matched: true };
    compared.push(runId);
  }
  // Older occurrences whose files were pruned stay in the rollout state.
  for (let i = 0; i < 6000; i++) {
    const id = `orch_${createHash('md5').update(`pruned-${i}`).digest('hex')}`;
    outcomes[id] = { createdAt: new Date(Date.UTC(2026, 8, 1) + i * 600_000).toISOString(), creationSequence: -6000 + i, matched: true };
    compared.push(id);
  }
  writeJson(join(root, '.orchestration-rollout.json'), {
    profiles: { ReviewReport: { state: 'shadow', streak: 50, comparedOccurrences: compared, outcomes, mismatches: [] } },
    switches: [],
  });
  return { occurrences, rolloutKb: Math.round(statSync(join(root, '.orchestration-rollout.json')).size / 1024) };
}

/** A JSONL file of about the given size, written in one pass. */
export function writeJsonl(path, bytes, line) {
  mkdirSync(dirname(path), { recursive: true });
  const fd = openSync(path, 'w');
  let size = 0;
  for (let i = 0; size < bytes; i++) {
    const text = JSON.stringify(line(i)) + '\n';
    writeSync(fd, text);
    size += text.length;
  }
  closeSync(fd);
}

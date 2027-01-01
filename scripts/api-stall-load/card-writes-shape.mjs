// The board of the card-write measurement (AGT-5691): `generate-workspace.mjs
// --shape card-writes`.
//
// 2,800 open and completed cards and no archive, like the live board of
// 29 December 2026. The 140 cards in Human Review can be accepted without an
// override: each has a commit on the published develop branch, a passed gate
// for exactly that tree and a passed content review of its brief.

import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

export const CARD_WRITES = { cards: 2800, humanReview: 140, filesPerCard: 8 };

// No card in Progress or Auto Review: startup recovery would move them during the run.
const OPEN_LANES = [['0-backlog', 180], ['1-preparation', 20], ['2-ready', 40]];

// After the review funnel exists, so its backfill leaves the cards in their lane.
const REVIEW_SINCE = '2026-12-20T08:00:00.000Z';

export function cardWritesLane(index) {
  if (index < CARD_WRITES.humanReview) return '5-human-review';
  let seen = CARD_WRITES.humanReview;
  for (const [lane, count] of OPEN_LANES) {
    seen += count;
    if (index < seen) return lane;
  }
  return '6-completed';
}

/** Adds one published commit per review card and the evidence that lets it be accepted. */
export function writeReviewDeliveries(repo, folders, git) {
  const base = git(repo, 'rev-parse', 'HEAD').trim();
  const stream = [];
  folders.forEach(({ key }, i) => {
    const message = `${key}: deliver`;
    const body = `Delivery of ${key}.\n`;
    stream.push(`commit refs/heads/develop\nmark :${i + 1}\ncommitter Stall Load <stall-load@example.invalid> ${1780000000 + i} +0000\n`
      + `data ${Buffer.byteLength(message)}\n${message}\nfrom ${i === 0 ? base : `:${i}`}\n`
      + `M 100644 inline load/${key}.txt\ndata ${Buffer.byteLength(body)}\n${body}\n`);
  });
  const marks = join(repo, '.git', 'card-writes.marks');
  execFileSync('git', ['fast-import', '--quiet', '--force', `--export-marks=${marks}`], { cwd: repo, input: stream.join(''), windowsHide: true });
  const shaByMark = new Map(readFileSync(marks, 'utf8').trim().split('\n').map((line) => line.split(' ')));
  git(repo, 'reset', '--quiet', '--hard', 'develop');
  git(repo, 'push', '--quiet', 'origin', 'develop');

  folders.forEach(({ key, dir }, i) => {
    const sha = shaByMark.get(`:${i + 1}`);
    const at = new Date((1780000000 + i) * 1000).toISOString();
    const write = (name, value) => {
      const path = join(dir, name);
      mkdirSync(dirname(path), { recursive: true });
      writeFileSync(path, JSON.stringify(value, null, 2) + '\n');
    };
    const card = JSON.parse(readFileSync(join(dir, 'task.json'), 'utf8'));
    write('task.json', { ...card, enteredLaneAt: REVIEW_SINCE, noBranchExpected: false, commits: [{
      sha, shortSha: sha.slice(0, 7), message: `${key}: deliver`, filesChanged: 1, files: [`load/${key}.txt`], at,
    }] });
    write('integration-verification.json', {
      version: 1, state: 'integrated-verified', sha, integrationBranch: 'develop', deliveryShas: [sha], evidence: 'merge-gate',
      gateVerdict: 'Ok', gateFailed: false, reason: 'The merge gate passed on this tree.', recordedAtUtc: at,
    });
    const briefVersion = createHash('sha256').update(readFileSync(join(dir, 'prompt.md'))).digest('hex');
    write('content-review-context.json', { briefVersion, runAttemptId: null, reviewedAt: at });
    write('aspect-requirement-fit.json', {
      aspect: 'requirement-fit', status: 'pass', summary: 'The delivery meets the brief.',
      evidenceChecked: 'The published diff.', details: 'The delivery meets the brief.',
    });
  });
}

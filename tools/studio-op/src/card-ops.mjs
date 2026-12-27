// AGT-4782: single-card operations that needed raw API calls or the Studio UI on 6 December 2026:
// run and review attempts, an operator park that holds a card out of dispatch in its lane,
// reading and replacing the brief, deleting an unstarted draft, and the short summary.
// AGT-5029: the operator mark that lets a card run alone in its project.
import fs from 'node:fs';
import { usage } from './args.mjs';
import { isTokenShaped } from './credential.mjs';
import { EXIT } from './exit-codes.mjs';
import { OperationError } from './studio.mjs';
import { cardWrite, readCard } from './commands.mjs';

const enc = encodeURIComponent;
const MAX_BRIEF_BYTES = 256 * 1024;
const SUMMARY_MAX = 1000;
const PARK_REASON = { min: 8, max: 500 };
const EXCLUSIVE_REASON = { min: 8, max: 500 };
const STOP_WAIT = { attempts: 30, delayMs: 2000 };
const DIFF_LINES = 40;

function key1(positionals, usageLine) {
  const [card, ...rest] = positionals;
  if (!card || rest.length) throw usage('missing-argument', usageLine);
  return card;
}

function lines(...parts) {
  return parts.flat().filter(part => part !== null && part !== undefined && part !== '').join('\n');
}

export function briefFindingLines(briefCheck) {
  if (briefCheck?.status !== 'findings') return [];
  return (briefCheck.findings ?? []).flatMap(({ item, quote, proposal }) =>
    [`  Item: ${item}`, `  Quote: ${quote}`, `  Proposal: ${proposal}`]);
}

function refused(code, message, body = {}) {
  return new OperationError(code, message, { exitCode: EXIT.CONFLICT, body: { message, ...body } });
}

function noToken(text, what) {
  if (isTokenShaped(text))
    throw usage('token-in-content', `${what} contains a token-shaped value. Remove it; if it is a real token, ask the Owner to revoke it.`);
  return text;
}

/** One-line operator text, as Studio stores it on the card and in the timeline. */
function oneLine(value, what, { min, max }) {
  const text = noToken(String(value ?? ''), what).trim();
  if (text.length < min || text.length > max || /[\r\n]/.test(text))
    throw usage(`${what}-invalid`, `The ${what} is one line of ${min} to ${max} characters.`);
  return text;
}

/** A summary as the create and summary routes accept it: at most 1,000 characters. */
export function checkedSummary(value) {
  const text = noToken(String(value ?? ''), 'The summary').trim();
  if (!text) throw usage('summary-empty', 'Give the summary text.');
  if (text.length > SUMMARY_MAX) throw usage('summary-too-long', `The summary is at most ${SUMMARY_MAX} characters; this one has ${text.length}.`);
  return text;
}

export function checkedShortVersion(value) {
  if (typeof value !== 'string' || value.length > 280 || !value.trim()
      || value.trim().split(/(?<=[.!?。！？])\s+|(?<=[。！？])(?=\S)/u).length > 3)
    throw usage('invalid-short-version', 'Give up to three sentences in 280 characters.');
  return noToken(value.trim(), 'The short version');
}

// --- attempts -------------------------------------------------------------

const optional = promise => promise.catch(error => {
  if ([403, 404].includes(error.status)) return null;
  throw error;
});

const leased = attempt => String(attempt?.state ?? '').toLowerCase() === 'leased';

/**
 * The attempt authority's record of a card. It is keyed by the card key; a
 * legacy card may be keyed by its task key or id, so those are tried when the
 * key has no attempts.
 */
export async function readAttempts(ctx, key, project, card) {
  const read = name => ctx.client.request('GET', `/api/attempts/tasks/${enc(name)}`);
  let projection = await read(key);
  if (!(projection.runAttempts?.length || projection.reviewAttempts?.length)) {
    card ??= await readCard(ctx, key, project);
    for (const name of [card.taskKey, card.id].filter(value => value && value.toLowerCase() !== key.toLowerCase())) {
      const other = await read(name);
      if (other.runAttempts?.length || other.reviewAttempts?.length) { projection = other; break; }
    }
  }
  return projection;
}

function runRow(run, current) {
  const lease = run.lease ?? null;
  return { kind: 'run', attemptId: run.attemptId, current: run.attemptId === current, state: run.state,
    runner: lease?.executorDisplayName ?? lease?.executorId ?? null, host: lease?.hostId ?? null,
    createdAt: run.createdAt, startedAt: lease?.acquiredAt ?? null, leaseExpiresAt: lease?.expiresAt ?? null,
    completionPending: run.completionPending === true, completionPendingSince: run.completionPendingSince ?? null,
    resultBranch: run.resultEnvelope?.immutableRemoteRef ?? null, resultSha: run.resultSha ?? null,
    terminalAt: run.terminalAt ?? null, outcome: run.terminalOutcome ?? null, terminalReason: run.terminalReason ?? null };
}

function reviewRow(review, current) {
  const lease = review.lease ?? null;
  return { kind: 'review', attemptId: review.attemptId, current: review.attemptId === current, state: review.state,
    runner: lease?.executorDisplayName ?? lease?.executorId ?? null, host: lease?.hostId ?? null,
    createdAt: review.createdAt, startedAt: lease?.acquiredAt ?? null, leaseExpiresAt: lease?.expiresAt ?? null,
    completionPending: false, completionPendingSince: null, sourceRunAttemptId: review.sourceRunAttemptId ?? null,
    resultBranch: review.subject?.resultRef ?? null, resultSha: review.testedResultSha ?? review.subject?.expectedResultSha ?? null,
    terminalAt: review.terminalAt ?? null, outcome: review.outcome ?? null,
    terminalReason: review.terminalReason ?? review.failureClassification ?? null };
}

function attemptLine(row) {
  return lines(
    `${row.current ? '*' : ' '} ${row.kind} ${row.attemptId} ${row.state}${row.outcome ? ` ${row.outcome}` : ''}`
      + ` runner=${row.runner ?? '-'} started=${row.startedAt ?? '-'} lease-expires=${row.leaseExpiresAt ?? '-'}`
      + ` pending=${row.completionPending ? `yes since ${row.completionPendingSince ?? 'unknown'}` : 'no'}`,
    `    branch=${row.resultBranch ?? '-'} reason=${row.terminalReason ?? '-'}`);
}

/** Whether the card has a leased run attempt: a run that is live now. */
async function liveRun(ctx, key, project) {
  const projection = await optional(readAttempts(ctx, key, project));
  const run = projection?.currentRunAttempt;
  return leased(run) ? run : null;
}

// --- brief ----------------------------------------------------------------

/**
 * A short line diff of two briefs: the changed lines with one context line,
 * at most {@link DIFF_LINES} lines, and the counts. Uses the longest common
 * subsequence; a brief too large for it reports the counts only.
 */
export function briefDiff(before, after) {
  const split = text => text.replace(/\r?\n$/, '').split(/\r?\n/);
  const a = split(before);
  const b = split(after);
  if (a.length * b.length > 4_000_000) {
    const kept = new Set(a);
    const added = b.filter(line => !kept.has(line)).length;
    return { added, removed: Math.max(0, a.length - (b.length - added)), lines: ['(brief too large for a line diff)'] };
  }
  const table = Array.from({ length: a.length + 1 }, () => new Uint32Array(b.length + 1));
  for (let i = a.length - 1; i >= 0; i--)
    for (let j = b.length - 1; j >= 0; j--)
      table[i][j] = a[i] === b[j] ? table[i + 1][j + 1] + 1 : Math.max(table[i + 1][j], table[i][j + 1]);
  const ops = [];
  let i = 0;
  let j = 0;
  while (i < a.length || j < b.length) {
    if (i < a.length && j < b.length && a[i] === b[j]) { ops.push([' ', a[i]]); i++; j++; }
    else if (i < a.length && (j >= b.length || table[i + 1][j] >= table[i][j + 1])) ops.push(['-', a[i++]]);
    else ops.push(['+', b[j++]]);
  }
  const changed = ops.map((op, index) => op[0] !== ' ' ? index : -1).filter(index => index >= 0);
  const shown = new Set(changed.flatMap(index => [index - 1, index, index + 1]).filter(index => index >= 0 && index < ops.length));
  const out = [];
  let previous = -2;
  for (const index of [...shown].sort((x, y) => x - y)) {
    if (index !== previous + 1 && out.length) out.push('...');
    out.push(`${ops[index][0]} ${ops[index][1]}`);
    previous = index;
  }
  const added = ops.filter(op => op[0] === '+').length;
  const removed = ops.filter(op => op[0] === '-').length;
  return { added, removed,
    lines: out.length > DIFF_LINES ? [...out.slice(0, DIFF_LINES), `... ${out.length - DIFF_LINES} more diff lines`] : out };
}

function readBriefFile(file) {
  let text;
  try {
    if (fs.statSync(file).size > MAX_BRIEF_BYTES) throw usage('text-file-too-large', `--file is larger than ${MAX_BRIEF_BYTES / 1024} KB.`);
    text = fs.readFileSync(file, 'utf8');
  } catch (error) {
    if (error instanceof OperationError) throw error;
    throw usage('text-file-unreadable', `Cannot read --file ${file} (${error.code}).`);
  }
  noToken(text, '--file');
  if (!text.trim()) throw usage('empty-brief', 'The brief file is empty.');
  return text;
}

async function readBrief(ctx, key, project) {
  const detail = await ctx.client.request('GET', `/api/tasks/${enc(key)}`, { query: { project } });
  return { card: detail?.info ?? detail, brief: detail?.promptMarkdown ?? '' };
}

// --- park -----------------------------------------------------------------

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

/**
 * Parks the card, after stopping its live run when --stop asks for it. The
 * server refuses a park while a run is live (409 run-live); after a stop the
 * park is repeated until the run has ended, for about a minute.
 */
async function park(ctx, key, project, reason, stop) {
  const live = await liveRun(ctx, key, project);
  if (live && !stop)
    throw refused('run-live', `${key} has a live run (${live.attemptId}). Parking does not touch a live attempt; add --stop to stop it first.`,
      { attemptId: live.attemptId });
  let stopped = null;
  if (stop && live) stopped = await cardWrite(ctx, key, project, 'POST', '/stop');
  for (let attempt = 0; ; attempt++) {
    try {
      return { answer: await cardWrite(ctx, key, project, 'POST', '/park', { reason }), stopped };
    } catch (error) {
      if (!(stop && error.code === 'run-live' && attempt < STOP_WAIT.attempts)) throw error;
      if (attempt === 0) ctx.output.note(`Waiting for the run of ${key} to stop before parking.`);
      await (ctx.waitForStop ?? sleep)(STOP_WAIT.delayMs);
    }
  }
}

export const cardCommands = {
  attempts: {
    summary: 'attempts KEY: current and earlier run and review attempts with runner, lease, pending completion and result branch.',
    spec: { project: 'string' },
    async run(ctx, positionals, options) {
      const key = key1(positionals, 'attempts KEY [--project NAME]');
      const projection = await readAttempts(ctx, key, options.project);
      const runs = (projection.runAttempts ?? []).map(run => runRow(run, projection.currentRunAttempt?.attemptId));
      const reviews = (projection.reviewAttempts ?? []).map(review => reviewRow(review, projection.currentReviewAttempt?.attemptId));
      // Newest first within each kind; the current attempt is marked with *.
      const newest = (left, right) => String(right.createdAt).localeCompare(String(left.createdAt));
      const attempts = [...runs.sort(newest), ...reviews.sort(newest)];
      const pending = runs.filter(row => row.completionPending);
      return { data: { key, taskKey: projection.taskKey, legacyTask: projection.legacyTask === true, attempts },
        text: lines(
          attempts.length === 0 ? `${key} has no run or review attempt${projection.legacyTask ? ' (legacy card)' : ''}.` : null,
          attempts.map(attemptLine),
          pending.map(row => `Completion pending: run ${row.attemptId} since ${row.completionPendingSince ?? 'unknown'}; the claim skips ${key} until it settles.`)) };
    },
  },

  park: {
    summary: 'park KEY --reason "...": hold a card out of dispatch in its lane; --stop stops a live run first.',
    spec: { project: 'string', reason: 'string', stop: 'boolean' },
    async run(ctx, positionals, options) {
      const key = key1(positionals, 'park KEY --reason "why" [--stop] [--project NAME]');
      if (options.reason === undefined) throw usage('park-reason-required', 'park needs --reason; Studio shows it on the card and in the queue.');
      const reason = oneLine(options.reason, 'reason', PARK_REASON);
      const { answer, stopped } = await park(ctx, key, options.project, reason, options.stop === true);
      const parked = answer?.operatorPark ?? { reason };
      return { data: { key, parked, stopped: Boolean(stopped), answer },
        text: lines(stopped ? `Stopped the live run of ${key}.` : null,
          `Parked ${key} in ${answer?.state ?? 'its lane'}: ${parked.reason}. No runner claims it until studio-op unpark ${key}.`) };
    },
  },

  unpark: {
    summary: 'unpark KEY: return a parked card to dispatch in its lane.',
    spec: { project: 'string' },
    async run(ctx, positionals, options) {
      const key = key1(positionals, 'unpark KEY [--project NAME]');
      const answer = await cardWrite(ctx, key, options.project, 'POST', '/unpark');
      return { data: { key, wasParked: answer?.wasParked ?? null, answer },
        text: answer?.wasParked === false ? `${key} was not parked.` : `Unparked ${key}; it is offered to dispatch again in ${answer?.state ?? 'its lane'}.` };
    },
  },

  // AGT-5029: the operator mark "run alone in this project".
  exclusive: {
    summary: 'exclusive KEY on --reason "..." | off: let the card run alone in its project, or allow parallel runs again.',
    spec: { project: 'string', reason: 'string' },
    async run(ctx, positionals, options) {
      const usageLine = 'exclusive KEY on --reason "why" | exclusive KEY off [--project NAME]';
      const [key, state, ...rest] = positionals;
      if (!key || !['on', 'off'].includes(state) || rest.length) throw usage('missing-argument', usageLine);
      if (state === 'off') {
        if (options.reason !== undefined) throw usage('unexpected-option', 'exclusive KEY off takes no --reason.');
        const answer = await cardWrite(ctx, key, options.project, 'PUT', '/exclusive', { exclusive: false });
        return { data: { key, exclusive: null, changed: answer?.changed ?? null, answer },
          text: answer?.changed === false ? `${key} was not marked to run alone.`
            : `${key} no longer runs alone; other cards of its project may run beside it.` };
      }
      if (options.reason === undefined)
        throw usage('exclusive-reason-required', 'exclusive KEY on needs --reason; Studio records it on the card and in its timeline.');
      const reason = oneLine(options.reason, 'reason', EXCLUSIVE_REASON);
      const answer = await cardWrite(ctx, key, options.project, 'PUT', '/exclusive', { exclusive: true, reason });
      const mark = answer?.exclusive ?? { reason };
      return { data: { key, exclusive: mark, changed: answer?.changed ?? null, answer },
        text: `${key} runs alone in its project: ${mark.reason}. It starts only when no other card of the project runs, `
          + `and nothing else starts while it runs. Clear it with studio-op exclusive ${key} off.` };
    },
  },

  // AGT-5422: the loss of "where the time goes" a card should reduce, and its target.
  improvement: {
    summary: 'improvement KEY --loss LOSS --target MINUTES | --clear: name the loss a card should reduce, or remove it.',
    spec: { project: 'string', loss: 'string', target: 'string', clear: 'boolean' },
    async run(ctx, positionals, options) {
      const usageLine = 'improvement KEY --loss LOSS --target MINUTES | improvement KEY --clear [--project NAME]';
      const key = key1(positionals, usageLine);
      if (options.clear) {
        if (options.loss !== undefined || options.target !== undefined) throw usage('unexpected-option', '--clear takes no --loss or --target.');
        const answer = await cardWrite(ctx, key, options.project, 'DELETE', '/improvement');
        return { data: { key, improvement: null, answer }, text: `${key} no longer names a loss.` };
      }
      const lossKey = options.loss?.trim();
      if (!lossKey || !options.target?.trim()) throw usage('missing-option', usageLine);
      const targetMinutesPerCard = Number(options.target);
      if (!Number.isFinite(targetMinutesPerCard) || targetMinutesPerCard < 0)
        throw usage('invalid-option', '--target must be a number of minutes per finished card, zero or more.');
      const answer = await cardWrite(ctx, key, options.project, 'PUT', '/improvement', { lossKey, targetMinutesPerCard });
      const improvement = answer?.improvement ?? { lossKey, targetMinutesPerCard };
      const start = improvement.startMinutesPerCard ?? null;
      return { data: { key, improvement, answer },
        text: `${key} should reduce ${improvement.lossKey} to ${improvement.targetMinutesPerCard} minutes per card`
          + (start === null ? '; no measured start value yet.' : `; it was ${start} on ${improvement.startDay}.`) };
    },
  },

  brief: {
    summary: 'brief KEY: print the brief; --file F replaces it and prints a short diff (refused while a run is live).',
    spec: { project: 'string', file: 'string' },
    async run(ctx, positionals, options) {
      const key = key1(positionals, 'brief KEY [--file FILE] [--project NAME]');
      const { brief } = await readBrief(ctx, key, options.project);
      if (options.file === undefined) return { data: { key, brief }, text: brief.replace(/\n$/, '') };
      const next = readBriefFile(options.file);
      if (next === brief) return { data: { key, changed: false }, text: `The brief of ${key} already has this text.` };
      // Studio refuses the write while a local CLI runs; a remote run is checked here.
      const live = await liveRun(ctx, key, options.project);
      if (live)
        throw refused('run-live', `${key} has a live run (${live.attemptId}); stop it before replacing the brief.`, { attemptId: live.attemptId });
      await cardWrite(ctx, key, options.project, 'PUT', '/files/prompt.md', { content: next });
      const diff = briefDiff(brief, next);
      return { data: { key, changed: true, added: diff.added, removed: diff.removed, diff: diff.lines },
        text: lines(`Replaced the brief of ${key}: ${diff.added} line${diff.added === 1 ? '' : 's'} added, ${diff.removed} removed.`, diff.lines) };
    },
  },

  delete: {
    summary: 'delete KEY --yes: delete a draft that never started; Studio refuses a card with run or delivery evidence.',
    spec: { project: 'string', yes: 'boolean', reason: 'string' },
    async run(ctx, positionals, options) {
      const key = key1(positionals, 'delete KEY --yes [--reason "why"] [--project NAME]');
      if (!options.yes) throw usage('confirmation-required', `Deleting ${key} cannot be undone; repeat with --yes. Retain started work with studio-op archive.`);
      const reason = options.reason === undefined ? undefined : oneLine(options.reason, 'reason', { min: 1, max: 500 });
      const card = await readCard(ctx, key, options.project);
      const project = options.project ?? card.projectName;
      const runs = (await optional(readAttempts(ctx, key, project)))?.runAttempts ?? [];
      if (runs.length)
        throw refused('card-started', `${key} has ${runs.length} run attempt${runs.length === 1 ? '' : 's'}; only a draft that never started is deleted. Use studio-op archive with --reason.`);
      const attention = await ctx.client.request('POST', `/api/tasks/${enc(key)}/attention`, { query: { project } });
      await ctx.client.request('DELETE', `/api/tasks/${enc(key)}`,
        { query: { project, reason }, headers: { 'If-Match': attention.revision } });
      const deleted = { key: card.key ?? key, title: card.title ?? null, lane: card.state ?? null, project };
      return { data: { deleted }, text: `Deleted ${deleted.key} "${deleted.title ?? ''}" from ${deleted.lane ?? 'its lane'} of ${project}.` };
    },
  },

  'short-version': {
    summary: 'short-version KEY [text]: read or replace the plain-language text shown first on a card.',
    spec: { project: 'string' },
    async run(ctx, positionals, options) {
      const [key, ...words] = positionals;
      if (!key) throw usage('missing-argument', 'short-version KEY [text] [--project NAME]');
      const card = words.length
        ? await cardWrite(ctx, key, options.project, 'PUT', '/short-version', { shortVersion: checkedShortVersion(words.join(' ')) })
        : await readCard(ctx, key, options.project);
      const shortVersion = card.shortVersion ?? null;
      const generated = card.shortVersionGenerated === true;
      return { data: { key, shortVersion, shortVersionGenerated: generated },
        text: lines(shortVersion ?? 'No short version yet.', generated ? 'Generated' : null) };
    },
  },

  summary: {
    summary: 'summary KEY "text": set the planning summary (at most 1,000 characters).',
    spec: { project: 'string' },
    async run(ctx, positionals, options) {
      const [key, ...words] = positionals;
      if (!key || !words.length) throw usage('missing-argument', 'summary KEY "text" [--project NAME]');
      const summary = checkedSummary(words.join(' '));
      const answer = await cardWrite(ctx, key, options.project, 'PUT', '/summary', { summary });
      return { data: { key, summary: answer?.summary ?? summary }, text: `Summary of ${key}: ${answer?.summary ?? summary}` };
    },
  },
};

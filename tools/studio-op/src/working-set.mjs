// The board-oriented operator commands share the existing client and write fence.
import fs from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { CLI_TYPES, cardWrite, checkedText, createdKey, readCard, readText, watchPathFor } from './commands.mjs';
import { usage, positiveInteger, required } from './args.mjs';
import { OperationError, apiPath, failure, restoredPathNote } from './studio.mjs';
import { EXIT } from './exit-codes.mjs';
import { acquireLocalLock, keepLease } from './watch.mjs';
import { isTokenShaped } from './credential.mjs';
import { claimsText, queueText, readClaims, readQueue } from './queue.mjs';
import { briefFindingLines, checkedShortVersion, checkedSummary, readAttempts } from './card-ops.mjs';
import { cardLink } from './card-link.mjs';

const enc = encodeURIComponent;
const lanes = {
  backlog: '0-backlog', preparation: '1-preparation', orchestratorPrep: '1a-orchestrator-prep',
  ready: '2-ready', progress: '3-progress', failedPickup: '3a-failed-pickup',
  codeNotComplete: '3b-code-not-complete', autoReview: '4-auto-review',
  humanReview: '5-human-review', escalated: '5e-escalated', completed: '6-completed', archive: '7-archive',
};
const BRIEF_CHECK_WAIT_MS = 15_000;
const BRIEF_CHECK_POLL_MS = 2_000;
const keyOf = card => card.key ?? card.taskKey ?? card.id;
const firstLine = value => String(value ?? '').split(/\r?\n/, 1)[0];
const oneLine = value => value.replace(/\s*[\r\n]+\s*/g, ' ').trim();
const textOf = value => typeof value === 'object' && value !== null ? JSON.stringify(value) : String(value ?? '-');
const sameKey = (left, right) => String(left).toLowerCase() === String(right).toLowerCase();
function needKeys(keys) {
  if (!keys.length || keys.some(key => !key)) throw usage('missing-argument', 'Name at least one card key.');
  return keys;
}
function laneOf(value) {
  if (['done', 'accepted', 'completed'].includes(value?.toLowerCase())) return lanes.completed;
  if (['archived'].includes(value?.toLowerCase())) return lanes.archive;
  const match = Object.entries(lanes).find(([name, state]) => sameKey(name, value) || sameKey(state, value));
  if (!match) throw usage('invalid-lane', `Unknown lane ${value}. Use a lane name or its full state.`);
  return match[1];
}
/** Runs `act` over `items` with at most `limit` requests in flight; results keep the input order. */
async function mapLimit(items, limit, act) {
  const results = new Array(items.length);
  let next = 0;
  const worker = async () => { while (next < items.length) { const index = next++; results[index] = await act(items[index], index); } };
  await Promise.all(Array.from({ length: Math.min(limit, items.length) }, worker));
  return results;
}
const READ_PARALLELISM = 6;

async function board(ctx) {
  const answer = await ctx.client.send('GET', '/api/tasks/grouped');
  // Right after a restart the board answers 202 while the index warms; that answer holds no cards.
  if (answer.status === 202)
    throw new OperationError('task-index-warming', 'Studio is still indexing cards; read the board again shortly.',
      { exitCode: EXIT.CONFLICT, status: 202, body: answer.body });
  if (answer.status < 200 || answer.status >= 300) throw failure('GET', '/api/tasks/grouped', answer);
  const grouped = answer.body ?? {};
  return Object.entries(grouped).flatMap(([lane, cards]) => lane !== 'review' && Array.isArray(cards)
    ? cards.map(card => ({ ...card, state: card.state ?? lanes[lane] ?? lane })) : []);
}
function summary(card, origin) {
  return { key: keyOf(card), lane: card.state, cli: card.cliType ?? card.agent ?? null,
    model: card.model ?? null, level: card.thinkingLevel ?? null,
    // AGT-4782: an operator park holds a card in its lane; a lane park waits for a decision.
    parkedReason: card.operatorPark?.reason ?? card.parkedBlocker?.reason ?? null,
    // AGT-5029: the operator mark "run alone in this project", with who and when.
    exclusive: card.exclusive ?? null,
    reviewVerdict: card.orchestratorVerdict ?? card.reviewProjection?.latestOutcome ?? null,
    integration: card.integration ?? null, briefCheck: card.briefCheck ?? null,
    link: cardLink(origin, card.key || card.id) };
}
function cardLine(card) {
  return `${card.key} ${card.lane} cli=${card.cli ?? '-'} model=${card.model ?? '-'} level=${card.level ?? '-'} parked=${firstLine(card.parkedReason) || '-'} review=${card.reviewVerdict ?? '-'} integration=${card.integration?.status ?? '-'}`
    + ` brief=${card.briefCheck?.status ?? '-'}(${card.briefCheck?.findings?.length ?? 0})`
    + (card.exclusive ? ` exclusive=${firstLine(card.exclusive.reason) || '-'} (by ${card.exclusive.by ?? '-'} at ${card.exclusive.at ?? '-'})` : '')
    + ` link=${card.link ?? '-'}`;
}
function result(data, text) { return { data, text }; }
function command(summary, run, spec = {}) { return { summary, run, spec, taskProtocol: true }; }

const doneLine = ({ key }) => `${key} done`;
const linkedDoneLine = item => [doneLine(item) + (item.answer.link ? ` ${item.answer.link}` : ''),
  ...noticeLines(item.answer)].join('\n');
/** What a successful move could not do, in the Studio's own words. */
const noticeLines = move => move.notice ? [move.notice] : [];

async function batch(keys, act, line = doneLine) {
  needKeys(keys);
  const items = [];
  // Card mutations are sequential. A failure leaves prior successes visible and stops the batch.
  for (const key of keys) {
    try { items.push({ key, answer: await act(key) }); }
    catch (error) {
      if (error instanceof OperationError) error.body = { ...(error.body ?? {}), completed: items, failedCard: key };
      throw error;
    }
  }
  return result({ items }, items.map(line).join('\n'));
}

async function observeReadyMove(ctx, move, project) {
  const signal = AbortSignal.timeout(BRIEF_CHECK_WAIT_MS);
  let latest = { ...move, briefCheck: null };
  try {
    for (;;) {
      const current = await readCard(ctx, move.card, project, { signal });
      latest = { ...move, lane: current.state, briefCheck: current.briefCheck ?? null };
      const status = latest.briefCheck?.status;
      // Canonical lane names sort in board order by their numeric prefixes.
      if (latest.lane === lanes.preparation
          || (latest.lane >= lanes.ready && status !== 'pending' && status !== 'running'))
        return { ...latest, briefCheckUnresolved: false };
      await delay(BRIEF_CHECK_POLL_MS, undefined, { signal });
    }
  } catch (error) {
    if (!signal.aborted) throw error;
    return { ...latest, briefCheckUnresolved: true };
  }
}

function briefCheckHeld(move) {
  return move.lane === lanes.preparation && move.briefCheck?.status === 'findings';
}

function readyMoveLines(move) {
  const lane = `${move.card} is in ${move.lane}.`;
  const link = move.link ? ` ${move.link}` : '';
  if (move.briefCheckUnresolved) {
    const status = move.briefCheck?.status;
    const detail = status ? ` (${status})` : '';
    return [`Last known lane for ${move.card} is ${move.lane}. The brief check is unresolved after 15 seconds${detail}.${link}`];
  }
  if (briefCheckHeld(move))
    return [`${lane} The brief check held the card.${link}`, ...briefFindingLines(move.briefCheck)];
  return [lane + link];
}

async function reoffer(ctx, keys, project) {
  const answer = await batch(keys, async key => {
    let rejection;
    await cardWrite(ctx, key, project, 'DELETE', '/dispatch-rejection', undefined, async () => {
      const card = await readCard(ctx, key, project);
      rejection = card.executionLocation?.lastRejection;
    });
    if (rejection) {
      // The clear route answers 200 even if the stored field could not be removed.
      // A newer refusal can appear on the next dispatch tick.
      const current = (await readCard(ctx, key, project)).executionLocation?.lastRejection;
      if (current && current.rejectedAtUtc === rejection.rejectedAtUtc && current.code === rejection.code
          && current.runnerId === rejection.runnerId && current.reason === rejection.reason)
        throw new OperationError('reoffer-not-applied', `${key} still shows the same dispatch rejection.`,
          { body: { rejection: current } });
    }
    return { reason: rejection?.reason ?? null };
  });
  answer.text = answer.data.items.map(({ key, answer: { reason } }) =>
    `${key} ${reason === null ? 'no rejection' : `cleared: ${oneLine(reason)}`}`).join('\n');
  return answer;
}

async function dependencies(ctx, key, dependsOn, project, relatedTo = undefined) {
  const card = await readCard(ctx, key, project);
  // /references replaces all relations. Preserve unrelated edges and fence the read too.
  const references = card.references ?? {};
  return cardWrite(ctx, key, project ?? card.projectName, 'PUT', '/references', {
    ...references, dependsOn, ...(relatedTo === undefined ? {} : { relatedTo }), expectedReferences: references,
  });
}
// The claim scan's Ready order (GET /api/tasks/ready-queue), not the board's project-by-project lane.
async function readyQueue(ctx, project) {
  return (await ctx.client.request('GET', '/api/tasks/ready-queue', { query: { project } })).cards ?? [];
}
const startsWith = (queue, keys) => keys.every((key, index) => sameKey(queue[index]?.key, key));

async function checkTopRun(ctx, key, card, project) {
  const { currentRunAttempt: run } = await readAttempts(ctx, keyOf(card), project, card);
  const expires = utcTime(run?.lease?.expiresAt);
  const live = sameKey(run?.state, 'leased') && (!Number.isFinite(expires) || expires > Date.now());
  const reason = run?.completionPending ? `a pending completion (${run.attemptId})`
    : live ? `a live run lease (${run.attemptId})`
    : card.executionLocation?.leaseState === 'active' ? 'a live run lease' : null;
  if (reason) throw new OperationError('top-refused', `${key} has ${reason}. Use --force to bypass this check.`,
    { exitCode: EXIT.CONFLICT, body: { key, lane: card.state, reason, attemptId: run?.attemptId ?? null } });
}

async function top(ctx, keys, project, force = false) {
  needKeys(keys);
  if (new Set(keys.map(key => key.toLowerCase())).size !== keys.length) throw usage('duplicate-key', 'Name each card once.');
  const cards = new Map();
  for (const key of keys) {
    const card = await readCard(ctx, key, project);
    if (!force) {
      if (![lanes.backlog, lanes.ready].includes(card.state)) {
        const reason = `is in ${card.state}. Top requires Backlog or Ready.`;
        throw new OperationError('top-refused', `${key} ${reason} Use --force to bypass this check.`,
          { exitCode: EXIT.CONFLICT, body: { key, lane: card.state, reason } });
      }
      await checkTopRun(ctx, key, card, project);
    }
    cards.set(key, card);
  }
  // Moves run last first at slot 0. The guarded move carries its source lane into the server's claim gate.
  const outside = keys.filter(key => cards.get(key).state !== lanes.ready);
  const items = outside.length ? (await batch(outside.reverse(), key => {
    const card = cards.get(key);
    const targetProject = force ? project : project ?? card.projectName;
    return cardWrite(ctx, key, targetProject, 'POST', '/move',
      { targetState: lanes.ready, targetIndex: 0, ...(force ? {} : { expectedSourceState: card.state }) },
      force ? undefined : () => checkTopRun(ctx, key, card, targetProject));
  })).data.items.reverse() : [];
  // The order field ranks cards within one project, so each project's queue gets its named cards at the head.
  const byProject = Map.groupBy(keys, key => cards.get(key).projectName ?? project);
  for (const [name, named] of byProject) {
    const queue = await readyQueue(ctx, name);
    if (startsWith(queue, named)) continue;
    // Same-lane order is a reorder of the whole lane, as a drag and drop on the board sends it.
    const head = named.map(key => queue.find(card => sameKey(card.key, key))).filter(Boolean);
    const rest = queue.filter(card => !head.includes(card));
    await ctx.client.request('POST', '/api/tasks/reorder',
      { body: { jobs: [...head, ...rest].map(card => ({ jobId: card.id, watchPath: card.watchPath })) } });
  }
  // Read back: a write that answered 200 but left the order unchanged is a failure.
  const positions = [];
  for (const [name, named] of byProject) {
    const queue = await readyQueue(ctx, name);
    for (const key of named) {
      const index = queue.findIndex(card => sameKey(card.key, key));
      positions.push({ key, project: name, position: index < 0 ? null : index + 1, of: queue.length });
    }
    if (!startsWith(queue, named)) {
      const actual = positions.filter(item => item.project === name)
        .map(item => `${item.key} ${item.position ? `at ${item.position} of ${item.of}` : 'not in Ready'}`).join(', ');
      const message = `Ready of ${name} does not start with ${named.join(', ')}: ${actual}.`;
      throw new OperationError('top-not-applied', message,
        { exitCode: EXIT.FAILURE, body: { message, project: name, expected: named, positions, moved: items } });
    }
  }
  return result({ items, positions }, positions.map(item => `${item.key} ${item.position} in Ready of ${item.project}`).join('\n'));
}
function snapshotReadPool() {
  const waiting = [];
  let active = 0;
  let firstFailure;
  return async read => {
    if (active === READ_PARALLELISM) await new Promise(resolve => waiting.push(resolve));
    else active++;
    try {
      if (firstFailure) throw firstFailure.error;
      return await read();
    } catch (error) {
      // Let in-flight reads settle and prevent queued reads from starting after a failure.
      firstFailure ??= { error };
      throw error;
    } finally {
      // A waiting read inherits this slot.
      const resume = waiting.shift();
      if (resume) resume();
      else active--;
    }
  };
}

function timeSnapshotRequests(ctx) {
  // request() and its retries call send() on the scoped client.
  const client = Object.create(ctx.client);
  client.send = async (method, path, options) => {
    const start = performance.now();
    try {
      return await ctx.client.send(method, path, options);
    } finally {
      ctx.output.note(`snap timing ${method} ${path} ${(performance.now() - start).toFixed(0)} ms`);
    }
  };
  return { ...ctx, client };
}

async function snapshot(ctx) {
  const read = snapshotReadPool();
  const cardsRead = read(() => board(ctx));
  const triageRead = read(() => ctx.client.request('GET', '/api/operator/batch-triage'));
  const pathsRead = read(() => ctx.client.request('GET', '/api/watch-paths'));
  const archiveRead = read(() => ctx.client.request('GET', '/api/tasks/archive', { query: { limit: 1 } }));

  // Start each group when its list arrives. Both groups share the same request limit.
  const gatesRead = pathsRead.then(paths => Promise.all(paths.map(project => read(async () => {
    const state = await ctx.client.request('GET', `/api/projects/${enc(project.name)}/batch-gate/state`);
    return { project: project.name, slots: state.gateSlots ?? null, pending: state.pending ?? [] };
  }))));
  // Board park summaries truncate reasons. Read the full reason before taking its first line.
  const escalatedRead = cardsRead.then(cards => Promise.all(cards.filter(card => card.state === lanes.escalated)
    .map(item => read(async () => {
      const card = await readCard(ctx, keyOf(item), item.projectName);
      return { key: keyOf(card), date: card.parkedBlocker?.parkedAt ?? card.enteredLaneAt ?? null,
        reason: firstLine(card.parkedBlocker?.reason ?? card.reviewProjection?.decisionRequired?.reason),
        link: cardLink(ctx.configuredOrigin, card.key || card.id) };
    }))));

  const [cards, triage, archive, gates, escalated] = await Promise.all([
    cardsRead, triageRead, archiveRead, gatesRead, escalatedRead,
  ]);
  const counts = Object.fromEntries(Object.values(lanes).map(lane => [lane, cards.filter(card => card.state === lane).length]));
  counts[lanes.archive] = archive.total;
  const progress = cards.filter(card => card.state === lanes.progress).map(card => summary(card, ctx.configuredOrigin));
  const acceptedReview = cards.filter(card => card.state === lanes.humanReview && card.orchestratorVerdict === 'accept')
    .map(card => summary(card, ctx.configuredOrigin));
  return { counts, progress, escalated, acceptedReview, gates,
    batches: (triage.projects ?? []).flatMap(project => (project.flights ?? []).map(flight => ({ project: project.project, ...flight }))) };
}

function jsonFile(file) {
  let value;
  try { value = fs.readFileSync(file, 'utf8'); }
  catch (error) { throw usage('file-unreadable', `Cannot read ${file} (${error.code}).`); }
  if (isTokenShaped(value)) throw usage('token-in-content', 'The input file contains a token-shaped value.');
  try { return JSON.parse(value); }
  catch { throw usage('invalid-json', `${file} must contain valid JSON.`); }
}
// A stable card key such as AGT-4732; bulk dependsOn and relatedTo may name an existing card with one.
const CARD_KEY = /^[A-Za-z][A-Za-z0-9]*-\d+$/;
// A card of an earlier, interrupted create run with the same title is reused for this long (AGT-4734).
const REUSE_WINDOW_MS = 24 * 3600_000;
// Server and local clocks may differ; a lost create answer is looked up from this far back.
const CLOCK_SKEW_MS = 5 * 60_000;
const CREATE_RETRIES = 2;
const CREATION_SOURCE = 'operator-agent';
const RELATIONS = ['dependsOn', 'relatedTo'];
// The fields of a card in a create file; any other name is refused before the first card exists.
const CARD_FIELDS = new Set(['id', 'title', 'project', 'mode', 'allowWebAccess', 'type', 'level', 'cli', 'model', 'prompt', 'summary', 'shortVersion', ...RELATIONS]);

function validateCards(input) {
  const cards = Array.isArray(input) ? input : input?.cards;
  if (!Array.isArray(cards) || !cards.length) throw usage('invalid-cards', 'The file must contain a nonempty array of cards, or {"cards": [...]} .');
  const byId = new Map();
  for (const [index, card] of cards.entries()) {
    if (!card || typeof card !== 'object' || !['title', 'project'].every(field => typeof card[field] === 'string' && card[field].trim()))
      throw usage('invalid-card', `Card ${index + 1} needs a title and project.`);
    const unknown = Object.keys(card).filter(field => !CARD_FIELDS.has(field));
    if (unknown.length) {
      const error = usage('unknown-field', `Card ${card.id ?? index + 1} has unknown field${unknown.length > 1 ? 's' : ''} ${unknown.join(', ')}; known fields are ${[...CARD_FIELDS].join(', ')}.`);
      error.body = { card: String(card.id ?? index + 1), fields: unknown };
      throw error;
    }
    card.localId = card.id ?? String(index + 1);
    if (typeof card.localId !== 'string' || byId.has(card.localId)) throw usage('invalid-local-id', 'Card local ids must be unique strings.');
    // The server stores an unknown type as chore; refuse it before any card exists.
    if (card.type !== undefined && !['bug', 'feature', 'chore'].includes(card.type))
      throw usage('invalid-card', `${card.localId}: type must be bug, feature or chore.`);
    if (card.cli !== undefined && !CLI_TYPES.includes(card.cli))
      throw usage('invalid-card', `${card.localId}: cli must be ${CLI_TYPES.join(', ')}.`);
    if (card.allowWebAccess !== undefined && typeof card.allowWebAccess !== 'boolean')
      throw usage('invalid-card', `${card.localId}: allowWebAccess must be true or false.`);
    for (const relation of RELATIONS)
      if (card[relation] !== undefined && (!Array.isArray(card[relation]) || card[relation].some(key => typeof key !== 'string')))
        throw usage('invalid-dependencies', `${card.localId}: ${relation} must be an array of local ids or card keys.`);
    if (card.shortVersion !== undefined) card.shortVersion = checkedShortVersion(card.shortVersion);
    if (card.summary !== undefined) {
      if (typeof card.summary !== 'string') throw usage('invalid-summary', `${card.localId}: summary must be a string.`);
      card.summary = checkedSummary(card.summary);
    }
    byId.set(card.localId, card);
  }
  // A name that is not a local id of this file must be the key of an existing card.
  for (const card of cards) for (const relation of RELATIONS) for (const id of card[relation] ?? [])
    if (!byId.has(id) && !CARD_KEY.test(id))
      throw usage('unknown-local-id', `${card.localId} names ${id} in ${relation}: neither a local id of this file nor a card key such as AGT-12.`);
  const visiting = new Set();
  const visited = new Set();
  function visit(card) {
    if (visiting.has(card.localId)) throw usage('dependency-cycle', 'The input cards contain a dependency cycle.');
    if (visited.has(card.localId)) return;
    visiting.add(card.localId);
    for (const id of card.dependsOn ?? []) if (byId.has(id)) visit(byId.get(id));
    visiting.delete(card.localId); visited.add(card.localId);
  }
  cards.forEach(visit);
  return { cards, external: [...new Set(cards.flatMap(card => RELATIONS.flatMap(relation => card[relation] ?? []))
    .filter(id => !byId.has(id)))] };
}

/** The stable key of every existing card a file names, read before the first write. */
async function existingKeys(ctx, keys) {
  return new Map(await mapLimit(keys, READ_PARALLELISM, async key => {
    try { return [key, keyOf(await readCard(ctx, key))]; }
    catch (error) {
      if (error.status !== 404) throw error;
      throw new OperationError('unknown-card', `${key} does not exist or is not readable; nothing was created.`,
        { exitCode: EXIT.NOT_FOUND, status: 404, body: error.body });
    }
  }));
}

/**
 * A card that studio-op created earlier with this title in this project, or
 * null: created by an operator agent since `since`, in one of `inLanes` when
 * given, and not one of `taken`. Studio has no idempotency key on create, so
 * title, project, creation source and time identify an earlier attempt.
 */
function earlierCard(cards, { title, project, since, inLanes = null, taken = new Set() }) {
  return cards.filter(card => card.title === title && sameKey(card.projectName, project)
    && card.creationSource === CREATION_SOURCE && utcTime(card.createdAt) >= since
    && (!inLanes || inLanes.includes(card.state)) && !taken.has(String(keyOf(card)).toLowerCase()))
    .sort((left, right) => utcTime(left.createdAt) - utcTime(right.createdAt))[0] ?? null;
}

/** Studio writes UTC times, some without a zone; Date.parse would read those as local time. */
function utcTime(value) {
  const text = String(value ?? '');
  return Date.parse(/(?:[zZ]|[+-]\d\d:?\d\d)$/.test(text) ? text : `${text}Z`);
}

/**
 * Creates one card and returns its stable key. Studio answers `taskKey`
 * beside the folder id; an older Studio answers `{ id, routing }` only, so
 * the key is then read from the card detail (AGT-4742).
 * When the answer is lost (timeout, unreachable, 5xx), the card may exist
 * already: studio-op looks for it before it sends the create again.
 */
async function postCard(ctx, body, project, taken) {
  const since = Date.now() - CLOCK_SKEW_MS;
  let answer;
  for (let attempt = 0; ; attempt++) {
    try { answer = await ctx.client.request('POST', '/api/tasks/', { body }); break; }
    catch (error) {
      if (!(error instanceof OperationError) || !(error.exitCode === EXIT.UNREACHABLE || error.status >= 500)) throw error;
      const earlier = earlierCard(await board(ctx), { title: body.title, project, since, taken });
      if (earlier) {
        ctx.output.note(`The create answer for "${body.title}" was lost (${error.code}); Studio has it as ${keyOf(earlier)}.`);
        return { key: keyOf(earlier), id: earlier.id, recovered: true };
      }
      if (attempt >= CREATE_RETRIES) throw error;
      ctx.output.note(`Create of "${body.title}" failed (${error.code}) and Studio has no such card; sending it again.`);
    }
  }
  // The card exists from here on: a failed key read names its id, so nobody sends the create again blindly.
  let key;
  try { key = await createdKey(ctx, answer, project); }
  catch (error) {
    if (error instanceof OperationError) error.body = { ...(error.body ?? {}), createdId: answer?.id ?? null };
    throw error;
  }
  if (!key) throw new OperationError('created-key-missing', `Studio created card ${answer?.id ?? body.title}, but its stable key could not be read from the create answer or the card detail.`,
    { body: { answer, createdId: answer?.id ?? null } });
  return { key, id: answer.id, answer };
}

function createBody(fields, watchPath, targetState) {
  return {
    id: fields.id, title: fields.title, watchPath, targetState, mode: fields.mode, taskType: fields.type ?? 'chore',
    thinkingLevel: fields.level, model: fields.model, promptMarkdown: fields.prompt, summary: fields.summary, shortVersion: fields.shortVersion,
    allowWebAccess: fields.allowWebAccess,
    ...(fields.cli ? { agent: fields.cli, cliType: fields.cli } : {}),
    creationSource: CREATION_SOURCE, createdBy: 'studio-op',
  };
}

async function createCards(ctx, file) {
  const { cards, external } = validateCards(jsonFile(file));
  const projects = new Map();
  // Resolve every project and every named existing card before the first mutation.
  for (const card of cards) if (!projects.has(card.project)) projects.set(card.project, await watchPathFor(ctx, card.project));
  const existing = await existingKeys(ctx, external);
  const created = [];
  try {
    // A rerun after an interrupted run reuses the cards that run left in Backlog or Ready instead of duplicating them.
    const before = await board(ctx);
    const taken = new Set();
    for (const card of cards) {
      const project = projects.get(card.project);
      const earlier = earlierCard(before, { title: card.title, project: project.name, since: Date.now() - REUSE_WINDOW_MS,
        inLanes: [lanes.backlog, lanes.ready], taken });
      const made = earlier ? { key: keyOf(earlier), reused: true }
        // File ids are local labels; they never become storage slugs.
        : await postCard(ctx, createBody({ ...card, id: undefined }, project.path, lanes.backlog), project.name, taken);
      taken.add(String(made.key).toLowerCase());
      created.push({ localId: card.localId, key: made.key, project: project.name,
        ...(made.reused ? { reused: true } : {}), ...(made.recovered ? { recovered: true } : {}) });
    }
    const keys = new Map([...existing, ...created.map(item => [item.localId, item.key])]);
    // Every card exists before references are set. No card reaches Ready before all edges exist.
    for (const card of cards) await dependencies(ctx, keys.get(card.localId), (card.dependsOn ?? []).map(id => keys.get(id)),
      projects.get(card.project).name, card.relatedTo?.map(id => keys.get(id)));
    for (const project of projects.keys()) await top(ctx, created.filter(card => card.project === projects.get(project).name).map(card => card.key), projects.get(project).name);
  } catch (error) {
    if (error instanceof OperationError) error.body = { ...(error.body ?? {}), created,
      recovery: 'Run the same file again: it reuses the cards listed in created instead of creating them twice.' };
    throw error;
  }
  return result({ cards: created }, created.map(card =>
    `${card.localId} -> ${card.key} Ready${card.reused ? ' (reused from an earlier run)' : ''}`).join('\n'));
}

/** `create --project P --title T`: one card, with the bulk file's route and dependency fields. */
async function createOne(ctx, options) {
  const project = required(options, 'project');
  const title = checkedText(required(options, 'title'), 'title');
  const prompt = options.promptFile ? readText(options.promptFile, 'prompt-file') : undefined;
  // AGT-4782: the card's short summary, at most 1,000 characters.
  const shortSummary = options.summary === undefined ? undefined : checkedSummary(options.summary);
  if (options.type && !['bug', 'feature', 'chore'].includes(options.type))
    throw usage('invalid-option', '--type must be bug, feature or chore.');
  if (options.cli && !CLI_TYPES.includes(options.cli)) throw usage('invalid-option', `--cli must be ${CLI_TYPES.join(', ')}.`);
  if (options.allowWebAccess !== undefined && !['true', 'false'].includes(options.allowWebAccess))
    throw usage('invalid-option', '--allow-web-access must be true or false.');
  const named = options.dependsOn ?? [];
  if (named.some(key => !CARD_KEY.test(key))) throw usage('invalid-option', '--depends-on takes a card key such as AGT-12.');
  const target = await watchPathFor(ctx, project);
  const dependsOn = [...(await existingKeys(ctx, [...new Set(named)])).values()];
  const lane = options.ready ? lanes.ready : lanes.backlog;
  // The create route's `project` takes an id, short code or path, not a display name, so the
  // card goes to the readable project's resolved watch path. A card with dependencies reaches
  // Ready only after its edges exist.
  const made = await postCard(ctx, createBody({ id: options.id, title, type: options.type, cli: options.cli, mode: options.mode,
    allowWebAccess: options.allowWebAccess === undefined ? undefined : options.allowWebAccess === 'true',
    model: options.model, level: options.thinking, prompt, summary: shortSummary,
    shortVersion: options.shortVersion === undefined ? undefined : checkedShortVersion(options.shortVersion) }, target.path, dependsOn.length ? lanes.backlog : lane), target.name, new Set());
  try {
    if (dependsOn.length) {
      await dependencies(ctx, made.key, dependsOn, target.name);
      if (options.ready) await cardWrite(ctx, made.key, target.name, 'POST', '/move', { targetState: lanes.ready });
    }
  } catch (error) {
    if (error instanceof OperationError) error.body = { ...(error.body ?? {}), created: [{ key: made.key, project: target.name }] };
    throw error;
  }
  return result({ project: target.name, lane, key: made.key, dependsOn, answer: made.answer ?? { id: made.id } },
    `Created ${made.key} in ${lane} of ${target.name}${dependsOn.length ? `, depends on ${dependsOn.join(', ')}` : ''}.`);
}

// The runner refreshes the 5-minute repository preflight proof only while it claims, so a stale
// proof follows a stall instead of causing it (AGT-4734). Studio before AGT-4734 says "awaiting delivery proof".
const STALE_PREFLIGHT = /(preflight is missing or stale); awaiting delivery proof/;
const isStalePreflight = reason => reason.class === 'admission' && /preflight is missing or stale/.test(reason.reason ?? '');
/** Dependency waits first, a stale preflight proof last, the published order otherwise. */
const blockRank = reason => reason.class === 'dependency' ? 0 : isStalePreflight(reason) ? 2 : 1;

async function why(ctx, key, project) {
  const card = await readCard(ctx, key, project);
  if (card.state === lanes.autoReview) return whyReview(ctx, key, card);
  if (card.state !== lanes.ready) return result({ key, lane: card.state, reasons: [] }, `${key} is in ${card.state}; why applies to Ready and Auto Review cards.`);
  const capacity = await ctx.client.request('GET', '/api/operator/coding-capacity');
  const pool = (capacity.projects ?? []).find(pool => sameKey(pool.project, project ?? card.projectName));
  const entry = (pool?.cards ?? capacity.fleet?.cards ?? []).find(item => sameKey(item.cardKey, keyOf(card)));
  const reasons = (entry?.blocks ?? []).map(block => ({ ...block, reason: String(block.reason ?? '').replace(STALE_PREFLIGHT, '$1; refreshes on the next claim') }))
    .map((block, index) => ({ block, index })).sort((left, right) => blockRank(left.block) - blockRank(right.block) || left.index - right.index)
    .map(item => item.block);
  if (pool && pool.freeSlots === 0) reasons.push({ class: 'slot', reason: `${pool.usedSlots}/${pool.totalSlots} coding slots used in ${pool.project}.` });
  if (!entry) reasons.push({ class: 'unknown', reason: 'The card is absent from the published coding-capacity snapshot; read it again after the board refresh.' });
  if (!reasons.length) reasons.push({ class: 'unexplained', reason: 'No published blocker; claimable capacity is a snapshot, not a dispatch permit. Check runner mode and the next pickup tick.' });
  return result({ key, lane: card.state, reasons, slots: pool ? { total: pool.totalSlots, used: pool.usedSlots, free: pool.freeSlots } : null },
    reasons.map(reason => `${key} ${reason.class}: ${reason.reason}`).join('\n'));
}

async function reviewStatus(ctx, card) {
  const queue = card.liveStatus?.queue;
  const lines = [];
  // The delivery queue publishes its position, last failure and conflict holder in the board sentence.
  const [detail, previousFailure] = (queue?.reason ?? '').split(/; previous attempt failed: (.*)/s, 2);
  if (queue?.state === 'reviewing') {
    const { executorId: runner, since } = queue;
    const overdue = Date.now() - utcTime(since) > 60 * 60_000;
    const reason = `reviewing on ${runner || 'an unnamed executor'}${since ? ` since ${since}` : ''}${overdue ? ' (over 60 minutes)' : ''}`;
    lines.push({ class: 'review', state: queue.state, runner, since, overdue, reason });
  } else if (queue?.state === 'integration' || (!queue && card.phase === 'integrating')) {
    const reason = detail || (card.phase === 'integrating' ? 'integrating' : 'waiting for delivery integration');
    lines.push({ class: 'integration', reason: oneLine(reason) });
  } else if (queue?.kind === 'review') {
    const reason = detail || (queue.position ? `review queue position ${queue.position}` : queue.state);
    if (reason) lines.push({ class: 'review', state: queue.state, reason: oneLine(reason) });
  }
  const failure = previousFailure ?? card.integration?.failure?.reason;
  if (failure?.trim()) lines.push({ class: 'last merge failure', reason: oneLine(failure) });

  const ownerKey = queue?.reasonCode === 'integration-conflict-hold'
    ? /^held by the conflict recovery of (\S+)/.exec(detail)?.[1] : null;
  if (ownerKey) {
    let owner;
    try { owner = await readCard(ctx, ownerKey, card.projectName); }
    catch (error) { if (![403, 404].includes(error.status)) throw error; }
    const key = owner?.key ?? ownerKey;
    const lane = owner?.state ?? null;
    const link = cardLink(ctx.configuredOrigin, owner?.key || owner?.id);
    lines.push({ class: 'integration conflict', owner: key, lane, link,
      reason: `${key} (${lane ?? 'lane unavailable'})${link ? ` ${link}` : ''}` });
  }
  return lines;
}

// Keep the claim endpoint's review host placement alongside the board's live status.
async function whyReview(ctx, key, card) {
  const reasons = await reviewStatus(ctx, card);
  const queue = await ctx.client.request('GET', '/api/runner/auto-review-queue');
  const placements = (queue.reviewPlacements ?? []).filter(item => sameKey(item.taskKey, keyOf(card))).map(item => ({
    class: 'review-host', code: item.placement.reason, decision: item.placement.decision, attemptId: item.attemptId,
    executorId: item.executorId, codingHost: item.placement.codingHostId, yieldingSince: item.placement.yieldingSince ?? null,
    observedAt: item.observedAt, reason: item.placement.detail,
  }));
  reasons.push(...placements);
  // AGT-5431: a machine that waits for memory refuses every queued review alike.
  if (card.phase !== 'integrating' && !['reviewing', 'integration'].includes(card.liveStatus?.queue?.state)) {
    const holds = (queue.lastEmptyReviewClaims ?? []).filter(item => item.reason === 'host-start-memory' && item.detail)
      .map(item => ({ class: 'admission', code: item.reason, executorId: item.executorId, observedAt: item.observedAt, reason: item.detail }));
    reasons.push(...holds.filter((hold, index) => holds.findIndex(other => other.reason === hold.reason) === index));
  }
  if (queue.unclaimableReason && sameKey(queue.oldestPendingTaskKey, keyOf(card)))
    reasons.push({ class: 'unclaimable', code: queue.unclaimableReason, attemptId: queue.oldestPendingAttemptId,
      reason: (queue.unclaimableMissingCapabilities ?? []).join(', ') || queue.unclaimableReason });
  if (!reasons.length) reasons.push({ class: 'unexplained', reason: 'No published review placement; no executor on the coding host has evaluated this review. Check the review queue and executor claims.' });
  return result({ key, lane: card.state, reasons },
    reasons.map(reason => `${key} ${reason.class}: ${reason.code ? `${reason.code}: ` : ''}${reason.reason}`).join('\n'));
}

/** Request bodies of put and post: inline, --body-file FILE, or stdin with - (AGT-4783). */
const RAW_BODY_MAX_BYTES = 4 * 1024 * 1024;

async function readStdin(stdin) {
  const chunks = [];
  let size = 0;
  for await (const chunk of stdin) {
    const bytes = typeof chunk === 'string' ? Buffer.from(chunk) : chunk;
    size += bytes.length;
    if (size > RAW_BODY_MAX_BYTES) throw usage('body-too-large', `The request body is larger than ${RAW_BODY_MAX_BYTES / 1024 / 1024} MB.`);
    chunks.push(bytes);
  }
  return Buffer.concat(chunks).toString('utf8');
}

async function rawBody(ctx, method, json, bodyFile) {
  if (method === 'GET') return { text: undefined, source: null };
  if (json !== undefined && bodyFile !== undefined)
    throw usage('body-ambiguous', 'Give the body once: inline JSON, - for stdin, or --body-file FILE.');
  if (bodyFile === '-' || (bodyFile === undefined && json === '-')) return { text: await readStdin(ctx.stdin), source: 'stdin' };
  if (bodyFile !== undefined) return { text: readText(bodyFile, 'body-file', RAW_BODY_MAX_BYTES), source: '--body-file' };
  return { text: json, source: 'argument' };
}

async function raw(ctx, method, args, options = {}) {
  const verb = method.toLowerCase();
  const shape = `${verb} PATH${method === 'GET' ? '' : ' (JSON | - | --body-file FILE)'}`;
  const [argument, json] = args;
  if (!argument || args.length > (method === 'GET' ? 1 : 2))
    throw usage('missing-argument', shape);
  const { text, source } = await rawBody(ctx, method, json, options.bodyFile);
  if (method !== 'GET' && text === undefined) throw usage('missing-argument', shape);
  let body;
  if (text !== undefined) {
    if (isTokenShaped(text)) throw usage('token-in-content', 'The JSON contains a token-shaped value.');
    try { body = JSON.parse(text); }
    catch { throw usage('invalid-json', `The request body (${source}) must be valid JSON; nothing was sent.`); }
  }
  const normalized = apiPath(argument);
  if (normalized.restoredFrom) ctx.output.note(restoredPathNote(normalized));
  const route = normalized.path;
  // Validate the origin before acquiring attention. Preserve the original query on both calls.
  const target = ctx.client.url(route);
  const match = target.pathname.match(/\/api\/tasks\/([^/]+)(\/.*)?$/);
  let answer;
  if (method !== 'GET' && match && !['batch', 'batch-move', 'reorder', 'reference-status'].includes(match[1]) && match[2] !== '/attention') {
    const attention = await ctx.client.request('POST', `/api/tasks/${match[1]}/attention${target.search}`);
    answer = await ctx.client.request(method, route, { body, headers: { 'If-Match': attention.revision } });
  } else answer = await ctx.client.request(method, route, { body });
  return result({ answer }, textOf(answer));
}

const RECONNECT_MAX_MS = 30_000;
/** A read the next poll may repeat: Studio unreachable, a 5xx answer, or the index still warming. */
const transient = error => error instanceof OperationError
  && (error.exitCode === EXIT.UNREACHABLE || error.status >= 500 || error.code === 'task-index-warming');

// Snapshot polling covers ordinary lane changes, which the decision stream omits.
// Ctrl-C (SIGINT), SIGTERM and --timeout end it with exit 0; a lost lease ends it with 28.
export async function watchBoard(ctx, options) {
  ctx.output.jsonLines = true;
  const interval = positiveInteger(options.interval ?? '2', 'interval', { max: 3600 });
  const timeout = options.timeout === undefined ? null : positiveInteger(options.timeout, 'timeout');
  const controller = new AbortController();
  const stop = () => controller.abort();
  process.once('SIGINT', stop); process.once('SIGTERM', stop);
  const timer = timeout === null ? null : setTimeout(stop, timeout * 1000);
  let lock = null;
  let lease = null;
  let keeper = null;
  let leaseLost = null;
  let previousCards = null;
  let previousRed = null;
  function emit(event) {
    const line = ctx.output.json ? JSON.stringify(event)
      : `${event.time} ${event.type} ${event.key ?? event.batchId} ${event.from ? `${event.from} -> ` : ''}${event.to ?? event.reason ?? ''}`;
    ctx.output.stdout.write(ctx.output.clean(`${line}\n`));
  }
  const pause = ms => delay(ms, null, { signal: controller.signal }).catch(error => { if (error.name !== 'AbortError') throw error; });
  try {
    lock = acquireLocalLock(ctx.configDir, { origin: ctx.client.base.origin, session: 'board-watch' });
    const granted = await ctx.client.request('POST', '/api/operator/watcher/lease', { body: { session: 'board-watch', takeOver: false } });
    lease = granted.lease;
    lock.update({ leaseId: lease.leaseId });
    keeper = keepLease(ctx.client, lease, { output: ctx.output, onLost: ({ code, held }) => {
      if (!held) lease = null;
      ctx.output.note(`The watcher lease is lost (${code}).`);
      leaseLost = code;
      stop();
    } });
    ctx.output.note('Watching lane, escalation and gate changes.');
    let backoff = 0;
    while (!controller.signal.aborted) {
      let cards, triage;
      try {
        [cards, triage] = await Promise.all([board(ctx), ctx.client.request('GET', '/api/operator/batch-triage')]);
      } catch (error) {
        if (!transient(error) || controller.signal.aborted) throw error;
        // Keep the last snapshot as the baseline, so the next good read reports what changed meanwhile.
        backoff = Math.min(Math.max(backoff * 2, interval * 1000), RECONNECT_MAX_MS);
        ctx.output.note(`Board read failed (${error.code}); reading again in ${Math.round(backoff / 1000)} s.`);
        await pause(backoff);
        continue;
      }
      backoff = 0;
      const current = new Map(cards.map(card => [`${card.projectName}:${keyOf(card)}`, card]));
      const now = new Date().toISOString();
      if (previousCards) for (const [id, card] of current) {
        const previous = previousCards.get(id);
        if (previous?.state !== card.state) emit({ time: now, type: 'lane.changed', key: keyOf(card), project: card.projectName, from: previous?.state ?? null, to: card.state });
        const marker = card.parkedBlocker?.parkedAt ?? card.enteredLaneAt;
        const priorMarker = previous?.parkedBlocker?.parkedAt ?? previous?.enteredLaneAt;
        if (card.state === lanes.escalated && (previous?.state !== card.state || marker !== priorMarker))
          emit({ time: now, type: 'escalation.opened', key: keyOf(card), project: card.projectName, reason: firstLine(card.parkedBlocker?.reason) });
      }
      if (previousCards) for (const [id, previous] of previousCards) {
        if (current.has(id)) continue;
        try {
          const card = await readCard(ctx, keyOf(previous), previous.projectName);
          if (card.state !== previous.state) emit({ time: now, type: 'lane.changed', key: keyOf(card), project: card.projectName, from: previous.state, to: card.state });
        } catch (error) {
          if (error.status === 404) continue;
          // The card is read again with the next snapshot, where it is still missing.
          if (transient(error)) { current.set(id, previous); continue; }
          throw error;
        }
      }
      const red = new Map();
      for (const project of triage.projects ?? []) for (const flight of project.flights ?? []) {
        if (flight.phase !== 'red' && !flight.isolating) continue;
        const id = `${project.project}:${flight.batchId}`;
        red.set(id, flight);
        if (previousRed && !previousRed.has(id)) emit({ time: now, type: 'gate.red', project: project.project, batchId: flight.batchId, reason: flight.phaseReason ?? flight.phase });
      }
      for (const project of triage.projects ?? []) for (const member of project.members ?? []) {
        if (!member.red) continue;
        const id = `${project.project}:card:${member.taskKey}`;
        red.set(id, member);
        if (previousRed && !previousRed.has(id)) emit({ time: now, type: 'gate.red', project: project.project, key: member.taskKey, reason: member.nextOperation?.reason ?? member.status });
      }
      previousCards = current; previousRed = red;
      if (!controller.signal.aborted) await pause(interval * 1000);
    }
    if (leaseLost) {
      ctx.output.error('watch', { code: leaseLost, message: `The watcher lease is lost (${leaseLost}); the board watch stopped.`,
        exitCode: EXIT.WATCHER_LEASE_LOST });
      return { streamed: true, exitCode: EXIT.WATCHER_LEASE_LOST };
    }
    return { streamed: true };
  } finally {
    stop(); clearTimeout(timer);
    await keeper?.stop();
    process.removeListener('SIGINT', stop); process.removeListener('SIGTERM', stop);
    if (lease) {
      try { await ctx.client.request('DELETE', `/api/operator/watcher/lease/${enc(lease.leaseId)}`); }
      catch (error) { ctx.output.note(`Watcher lease release failed: ${error.message}`); }
    }
    lock?.release();
  }
}

export function workingSetCommands(existing) {
  return {
    snap: command('Lane counts, Progress, escalations, accept verdicts, gates and open batches. Use --timing for request durations.', async (ctx, args, options) => {
      const data = await snapshot(options.timing ? timeSnapshotRequests(ctx) : ctx);
      return result(data, [Object.entries(data.counts).map(([lane, count]) => `${lane}=${count}`).join(' '),
        ...data.progress.map(card => `running ${card.key} ${card.cli ?? '-'} ${card.link ?? '-'}`),
        ...data.escalated.map(card => `escalated ${card.key} ${card.date ?? '-'} ${card.link ?? '-'} ${card.reason || '-'}`),
        ...data.acceptedReview.map(card => `accept ${card.key} ${card.link ?? '-'}`),
        ...data.gates.map(gate => `gate ${gate.project} slots=${textOf(gate.slots)} pending=${gate.pending.length}`),
        ...data.batches.map(flight => `batch ${flight.project} ${flight.batchId} ${flight.phase}`)].join('\n'));
    }, { timing: 'boolean' }),
    card: command('card KEY...: lane, route, parked reason, review, integration, brief check and the exclusive mark.', async (ctx, keys, options) => {
      const cards = [];
      for (const key of needKeys(keys)) cards.push(summary(await readCard(ctx, key, options.project), ctx.configuredOrigin));
      return result({ cards }, cards.flatMap(card => [cardLine(card), ...briefFindingLines(card.briefCheck)]).join('\n'));
    }, { project: 'string' }),
    ready: command('Ready cards in the order the remote claim scan offers them, with model and level.', async (ctx, args, options) => {
      if (args.length) throw usage('unexpected-argument', 'ready [--project PROJECT]');
      const cards = (await readyQueue(ctx, options.project)).map(card => ({ position: card.position, key: card.key,
        project: card.project, projectPosition: card.projectPosition, order: card.order, cli: card.cliType ?? null,
        model: card.model ?? null, level: card.thinkingLevel ?? null }));
      return result({ cards }, cards.map(card => `${card.position} ${card.key} ${card.project} ${card.model ?? '-'} ${card.level ?? '-'}`).join('\n') || 'Ready is empty.');
    }, { project: 'string' }),
    deps: command('deps [LANE...]: open dependency edges and predecessor lanes.', async (ctx, args) => {
      const selected = args.map(laneOf);
      const cards = (await board(ctx)).filter(card => ![lanes.completed, lanes.archive].includes(card.state) && (!selected.length || selected.includes(card.state)));
      const edges = [];
      for (const item of cards) {
        const card = await readCard(ctx, keyOf(item), item.projectName);
        for (const dependency of card.references?.dependsOn ?? []) {
          const key = typeof dependency === 'string' ? dependency : dependency.key;
          let predecessor;
          try { predecessor = await readCard(ctx, key); }
          catch (error) { if (error.status !== 404) throw error; }
          edges.push({ key: keyOf(card), lane: card.state, predecessor: key, predecessorLane: predecessor?.state ?? 'not-found',
            link: cardLink(ctx.configuredOrigin, card.key || card.id) });
        }
      }
      return result({ edges }, edges.map(edge => `${edge.key} -> ${edge.predecessor} ${edge.predecessorLane} ${edge.link ?? '-'}`).join('\n') || 'No dependency edges.');
    }),
    continue: { ...existing.continue, taskProtocol: true,
      async run(ctx, args, options) {
        const [key, file, level, cli, model] = args;
        needKeys([key]);
        if (args.length > 5) throw usage('unexpected-argument', 'continue KEY FILE [LEVEL] [CLI] [MODEL]');
        return existing.continue.run(ctx, [key], { ...options, promptFile: options.promptFile ?? file,
          thinking: options.thinking ?? level, cli: options.cli ?? cli, model: options.model ?? model });
      } },
    move: { ...existing.move, taskProtocol: true,
      summary: 'Move a card to another lane and report Ready brief-check outcomes. Use accept for completion. Archive needs --reason.',
      async run(ctx, args, options) {
        // Keep the existing KEY LANE spelling too.
        const laneFirst = Object.entries(lanes).some(([name, lane]) => sameKey(args[0], name) || sameKey(args[0], lane));
        const lane = laneOf(laneFirst ? args[0] : args[1]);
        const keys = laneFirst ? args.slice(1) : [args[0]];
        if (!laneFirst && args.length !== 2) throw usage('unexpected-argument', 'move LANE KEY...');
        const moved = await batch(keys, async key => {
          const { data } = await existing.move.run(ctx, [key, lane], options);
          return lane === lanes.ready ? observeReadyMove(ctx, data, options.project) : data;
        }, linkedDoneLine);
        if (lane !== lanes.ready) return moved;
        const outcomes = moved.data.items.map(item => item.answer);
        const held = outcomes.some(briefCheckHeld);
        return { data: moved.data, text: outcomes.flatMap(move => [...readyMoveLines(move), ...noticeLines(move)]).join('\n'),
          ok: !held, exitCode: held ? EXIT.BRIEF_CHECK_HELD : EXIT.OK };
      } },
    top: command('top KEY... [--force]: put cards first in Ready. Refuses cards outside Backlog or Ready, with a live run lease, or with pending completion unless forced.',
      (ctx, keys, options) => top(ctx, keys, options.project, options.force), { project: 'string', force: 'boolean' }),
    reoffer: command('reoffer KEY...: clear dispatch rejections and print the cleared reason for each card.',
      (ctx, keys, options) => reoffer(ctx, keys, options.project), { project: 'string' }),
    reroute: command('reroute CLI MODEL LEVEL KEY...: change the CLI, model and level of unclaimed cards.', async (ctx, args, options) => {
      const [cli, model, thinking, ...keys] = args;
      if (args.length < 4) throw usage('missing-argument', 'reroute CLI MODEL LEVEL KEY...');
      if (!CLI_TYPES.includes(cli)) throw usage('invalid-option', `CLI must be ${CLI_TYPES.join(', ')}.`);
      // The CLI write first, so the model write is normalized against the new CLI. Both writes are idempotent.
      const answer = await batch(keys, async key => ({
        cli: await cardWrite(ctx, key, options.project, 'PUT', '/cli-type', { cliType: cli }),
        model: await cardWrite(ctx, key, options.project, 'PUT', '/model', { model, thinkingLevel: thinking }),
      }));
      answer.text = keys.map(key => `${key} ${cli}/${model}/${thinking}`).join('\n');
      return answer;
    }, { project: 'string' }),
    depends: command('depends KEY DEP...: replace dependencies and preserve other relations.', async (ctx, [key, ...deps], options) => {
      needKeys([key]);
      const answer = await dependencies(ctx, key, deps, options.project);
      return result({ key, dependsOn: deps, answer }, `${key} depends on ${deps.join(', ') || '(none)'}`);
    }, { project: 'string' }),
    accept: { ...existing.accept, taskProtocol: true,
      // --batch carries its own card list, so it never needs a key (AGT-4801).
      run: (ctx, keys, options) => options.batch || keys.length === 1 ? existing.accept.run(ctx, keys, options)
        : batch(keys, key => existing.accept.run(ctx, [key], options).then(answer => answer.data), linkedDoneLine) },
    'accept-with-reason': command('accept-with-reason KEY "reason": request server-authorized completion override.', async (ctx, args, options) => {
      const [key, reason] = args;
      if (args.length !== 2 || !reason.trim()) throw usage('missing-argument', 'accept-with-reason KEY "reason"');
      if (isTokenShaped(reason)) throw usage('token-in-content', 'The reason contains a token-shaped value.');
      const answer = await cardWrite(ctx, key, options.project, 'POST', '/move', { targetState: '6-completed', operatorOverride: true, reason });
      return result({ key, answer }, `Accepted ${key}: ${reason}`);
    }, { project: 'string' }),
    create: command('Create a card (--project, --title; in Ready with --ready; --summary and --short-version set reader text), or every card of a JSON file: create FILE.',
      (ctx, args, options) => {
        if (!args.length) return createOne(ctx, options);
        if (args.length !== 1) throw usage('unexpected-argument', 'create FILE');
        return createCards(ctx, args[0]);
      }, { ready: 'boolean', project: 'string', title: 'string', promptFile: 'string', type: 'string', cli: 'string',
        id: 'string', mode: 'string', allowWebAccess: 'string', model: 'string', thinking: 'string', dependsOn: 'list', summary: 'string', shortVersion: 'string' }),
    quota: command('Subscription usage percent and reset times.', async ctx => {
      const { quota = [] } = await ctx.client.request('GET', '/api/operator/capacity');
      const subscriptions = quota.flatMap(item => {
        const snapshot = item.snapshot ?? {};
        const windows = snapshot.windows?.length ? snapshot.windows : [{ label: 'unknown' }];
        return windows.map(window => ({ cliType: item.cliType, subscriptionKey: snapshot.subscriptionKey ?? null,
          window: window.label, usedPercent: window.usedPct ?? null, resetAt: window.resetAt ?? null,
          status: snapshot.error ?? (snapshot.suspicious ? 'suspicious' : item.fresh ? 'fresh' : 'cached') }));
      });
      return result({ subscriptions }, subscriptions.map(item => `${item.cliType} ${item.subscriptionKey ?? '-'} ${item.window} ${item.usedPercent ?? '?'}% reset=${item.resetAt ?? 'unknown'} ${item.status}`).join('\n') || 'No subscription readings.');
    }),
    queue: command('Ready in dispatch order with the reason each card is not claimed, project limits and free slots per runner.', async (ctx, args, options) => {
      if (args.length) throw usage('unexpected-argument', 'queue [--project NAME]');
      const data = await readQueue(ctx, options.project);
      return result(data, queueText(data));
    }, { project: 'string' }),
    claims: command('Recent claim decisions per runner: claimed, refused with code, lease refused, starvation.', async (ctx, args, options) => {
      if (args.length) throw usage('unexpected-argument', 'claims [--runner NAME] [--since 15m] [--card KEY] [--limit N]');
      const data = await readClaims(ctx, options);
      return result(data, claimsText(data));
    }, { runner: 'string', since: 'string', card: 'string', limit: 'string' }),
    why: command('why [KEY]: Ready blockers or Auto Review activity, integration and host placement. Without a key, show the queue.', async (ctx, args, options) => {
      if (args.length > 1) throw usage('unexpected-argument', 'why [KEY]');
      if (!args.length) {
        const data = await readQueue(ctx, options.project);
        return result(data, queueText(data));
      }
      return why(ctx, args[0], options.project);
    }, { project: 'string' }),
    watch: { ...existing.watch, taskProtocol: true,
      summary: 'Print lane, escalation and red gate changes; --decisions keeps the decision watcher.',
      spec: { ...existing.watch.spec, interval: 'string', decisions: 'boolean' },
      run(ctx, args, options) {
        if (args.length) throw usage('unexpected-argument', 'watch takes options only.');
        if (options.decisions || options.session || options.fromStart || options.after || options.takeOver)
          return existing.watch.run(ctx, args, options);
        return watchBoard(ctx, options);
      } },
    get: command('get PATH: call the API; PATH may also be written without its leading slash (api/...).', (ctx, args, options) => raw(ctx, 'GET', args, options)),
    ...Object.fromEntries(['post', 'put'].map(verb => [verb,
      command(`${verb} PATH (JSON | - | --body-file FILE): call the API with a JSON body from the argument, stdin or a file, fencing card writes.`,
        (ctx, args, options) => raw(ctx, verb.toUpperCase(), args, options), { bodyFile: 'string' })])),
  };
}

// AGT-4780: the whole Ready queue with one reason per card, and the server's recent claim decisions.
import { usage, positiveInteger } from './args.mjs';

const sameKey = (left, right) => String(left ?? '').toLowerCase() === String(right ?? '').toLowerCase();
const CLAIM_DECISIONS = '/api/operator/claim-decisions';
// The queue reads refusals of the last 30 minutes; the server keeps up to 60.
const QUEUE_DECISION_SECONDS = 30 * 60;

// Claim refusal codes, as the claim records them, to the operator's reason classes.
const CODE_CLASSES = {
  'completion-pending': 'pending-completion',
  'earlier-run-still-leased': 'earlier-run-leased',
  'host-capability-missing': 'capability',
  'host-model-unavailable': 'capability',
  'capability-mismatch': 'capability',
  'model-unsupported': 'capability',
  'quota-admission': 'quota',
  'project-concurrency-full': 'project-limit',
  'parallel-conflict': 'overlap',
  'linked-integration-conflict': 'overlap',
};
// The first class present on a card is its current reason.
const PRIORITY = ['dependency', 'parked', 'pending-completion', 'earlier-run-leased', 'overlap', 'project-limit',
  'capability', 'quota', 'refused', 'dispatch-rule', 'admission', 'slot', 'behind', 'claimable'];
const REFUSAL = /^Last (?:observed )?claim refusal: ([a-z0-9-]+): (.*)$/s;

export function codeClass(code) {
  return CODE_CLASSES[code] ?? (/model|capabilit/.test(code ?? '') ? 'capability' : 'refused');
}

/** One published capacity block as an operator reason: { class, reason, code? }. */
export function blockReason(block) {
  const refusal = REFUSAL.exec(block.reason ?? '');
  if (refusal) return { class: codeClass(refusal[1]), code: refusal[1], reason: refusal[2] };
  if (['dependency', 'parked', 'quota'].includes(block.class)) return { class: block.class, reason: block.reason };
  if (/^Project has \d+ active tasks and allows \d+/.test(block.reason ?? '')) return { class: 'project-limit', reason: block.reason };
  if (/scope conflict|overlap/i.test(block.reason ?? '')) return { class: 'overlap', reason: block.reason };
  if (/No (?:free )?coding slot/i.test(block.reason ?? '')) return { class: 'slot', reason: block.reason };
  return { class: block.class ?? 'unknown', reason: block.reason };
}

const rank = reason => { const index = PRIORITY.indexOf(reason.class); return index < 0 ? PRIORITY.length : index; };
const isRefusal = decision => decision.kind === 'rejected' || decision.kind === 'lease-refused';

/**
 * Ready in dispatch order with the current reason for every card. Reads the
 * ready-queue order, the published coding capacity and the recent claim
 * decisions in parallel. An older Studio without the decision route still
 * answers from capacity alone.
 */
export async function readQueue(ctx, project) {
  const [ready, capacity, decisions] = await Promise.all([
    ctx.client.request('GET', '/api/tasks/ready-queue', { query: { project } }),
    ctx.client.request('GET', '/api/operator/coding-capacity'),
    ctx.client.request('GET', CLAIM_DECISIONS, { query: { sinceSeconds: QUEUE_DECISION_SECONDS } })
      .then(answer => answer.decisions ?? [], error => {
        if ([403, 404].includes(error.status)) return null;
        throw error;
      }),
  ]);
  const rows = (capacity.projects ?? []).filter(row => !project || sameKey(row.project, project));
  const rowOf = name => rows.find(row => sameKey(row.project, name));
  const refusals = new Map();
  let starvation = null;
  for (const decision of decisions ?? []) {
    if (isRefusal(decision)) refusals.set(String(decision.taskKey).toLowerCase(), decision);
    if (decision.kind === 'starvation') starvation = decision;
    if (decision.kind === 'starvation-recovered') starvation = null;
  }
  const claimableAhead = new Map();
  const cards = (ready.cards ?? []).map(card => {
    const row = rowOf(card.project);
    const entry = (row?.cards ?? capacity.fleet?.cards ?? []).find(item => sameKey(item.cardKey, card.key));
    const reasons = (entry?.blocks ?? []).map(blockReason);
    const refusal = refusals.get(String(card.key).toLowerCase());
    // Refusals before the card entered Ready belong to an earlier lane generation.
    const current = refusal && (!card.enteredLaneAt || new Date(refusal.lastAtUtc) >= new Date(card.enteredLaneAt)) ? refusal : null;
    for (const reason of reasons) if (reason.code && current && reason.code === current.code)
      Object.assign(reason, { runner: current.runnerName, count: current.count, since: current.firstAtUtc });
    if (current && !reasons.some(reason => reason.code === current.code))
      reasons.push({ class: codeClass(current.code), code: current.code, reason: current.reason, runner: current.runnerName,
        count: current.count, since: current.firstAtUtc });
    if (!reasons.length) {
      const cause = starvation?.causes?.find(item => sameKey(item.taskKey, card.key));
      const ahead = claimableAhead.get(card.project) ?? 0;
      const free = row ? row.admissibleSlots ?? row.freeSlots ?? 0 : null;
      if (!entry) reasons.push({ class: 'unknown', reason: 'The card is absent from the published coding-capacity snapshot; read again after the board refresh.' });
      else if (row && row.freeSlots === 0) reasons.push({ class: 'slot', reason: `${row.usedSlots}/${row.totalSlots} coding slots used in ${row.project}.` });
      else if (free === 0) reasons.push({ class: 'admission', reason: `no admissible slot of ${row.freeSlots} free: ${row.cause ?? 'admission holds'}` });
      else if (free !== null && ahead >= free) reasons.push({ class: 'behind', reason: `${ahead} claimable cards ahead for ${free} admissible slots.` });
      else reasons.push({ class: 'claimable', reason: cause ? `no published blocker; starvation watchdog: ${cause.cause}`
        : 'no published blocker; the next claim tick offers it.' });
    }
    if (entry && !entry.blocks?.length) claimableAhead.set(card.project, (claimableAhead.get(card.project) ?? 0) + 1);
    reasons.sort((left, right) => rank(left) - rank(right));
    return { position: card.position, key: card.key, project: card.project, model: card.model ?? null,
      level: card.thinkingLevel ?? null, reason: reasons[0], reasons };
  });
  const projects = rows.map(row => ({ project: row.project, limit: row.projectLimit ?? null,
    slots: { total: row.totalSlots, used: row.usedSlots, free: row.freeSlots, admissible: row.admissibleSlots ?? null },
    ready: row.ready, claimable: row.claimableNow, cause: row.cause ?? null, runners: row.runners ?? [] }));
  const runners = project ? [...new Map(projects.flatMap(row => row.runners).map(runner => [runner.runnerId, runner])).values()]
    : capacity.fleet?.runners ?? [];
  return { cards, projects, runners, claimDecisions: decisions === null ? 'unavailable' : 'available',
    starvation: starvation ? { at: starvation.lastAtUtc, waitingTasks: starvation.waitingTasks, availableSlots: starvation.availableSlots } : null };
}

function limitText(limit) {
  if (!limit) return 'limit unknown';
  const cards = limit.cards?.length ? ` (${limit.cards.join(', ')})` : '';
  return limit.limit == null ? `no project limit, ${limit.used} running${cards}` : `limit ${limit.used} of ${limit.limit}${cards}`;
}

export function queueText(data) {
  const lines = [
    ...data.projects.map(row => `project ${row.project}: ${limitText(row.limit)}; slots ${row.slots.used}/${row.slots.total} used, ${row.slots.free} free`
      + `${row.slots.admissible == null ? '' : `, ${row.slots.admissible} admissible`}; ready ${row.ready ?? '-'}, claimable ${row.claimable ?? '-'}`),
    ...data.runners.map(runner => `runner ${runner.runnerName ?? runner.runnerId}: ${runner.freeSlots} free of ${runner.totalSlots}`
      + ` (${runner.usedSlots} used, ${runner.admissibleSlots} admissible)`),
    ...(data.claimDecisions === 'unavailable' ? ['claim decisions unavailable on this Studio; reasons come from capacity only'] : []),
    ...(data.starvation ? [`starvation since ${data.starvation.at}: ${data.starvation.waitingTasks} waiting, ${data.starvation.availableSlots} free slots`] : []),
    ...data.cards.map(card => {
      const reason = card.reason;
      const where = reason.runner ? ` @${reason.runner}` : '';
      const repeats = reason.count > 1 ? ` (x${reason.count})` : '';
      const more = card.reasons.length > 1 ? ` [+${card.reasons.length - 1}]` : '';
      return `${card.position} ${card.key} ${card.model ?? '-'} ${card.level ?? '-'} ${reason.class}${where}: ${reason.reason}${repeats}${more}`;
    }),
  ];
  return data.cards.length ? lines.join('\n') : [...lines, 'Ready is empty.'].join('\n');
}

/** "15m", "90s", "2h" or bare minutes, as seconds. */
export function sinceSeconds(value) {
  const match = /^(\d+)([smh]?)$/.exec(String(value ?? '').trim());
  if (!match) throw usage('invalid-option', '--since takes a duration such as 90s, 15m or 2h.');
  return positiveInteger(match[1], 'since') * ({ s: 1, m: 60, h: 3600 }[match[2] || 'm']);
}

export async function readClaims(ctx, options) {
  const query = { runner: options.runner, card: options.card,
    sinceSeconds: options.since === undefined ? undefined : sinceSeconds(options.since),
    limit: options.limit === undefined ? undefined : positiveInteger(options.limit, 'limit', { max: 2000 }) };
  const answer = await ctx.client.request('GET', CLAIM_DECISIONS, { query });
  return { decisions: answer.decisions ?? [], truncated: answer.truncated ?? false,
    retentionMinutes: answer.retentionMinutes ?? null, observedAtUtc: answer.observedAtUtc ?? null };
}

const clock = value => String(value ?? '').replace(/^\d{4}-\d{2}-\d{2}T/, '').replace(/\.\d+Z$/, 'Z');

export function claimsText(data) {
  const lines = data.decisions.map(item => {
    const repeats = item.count > 1 ? ` x${item.count} since ${clock(item.firstAtUtc)}` : '';
    if (item.kind === 'starvation')
      return `${clock(item.lastAtUtc)} fleet starvation waiting=${item.waitingTasks} availableSlots=${item.availableSlots}${repeats}: `
        + (item.causes ?? []).map(cause => `${cause.taskKey}: ${cause.cause}`).join('; ');
    if (item.kind === 'starvation-recovered') return `${clock(item.lastAtUtc)} fleet starvation-recovered`;
    const detail = item.code ? ` ${item.code}${item.reason ? `: ${item.reason}` : ''}` : item.reason ? `: ${item.reason}` : '';
    return `${clock(item.lastAtUtc)} ${item.runnerName ?? item.runnerId} ${item.kind} ${item.taskKey}${repeats}${detail}`;
  });
  if (data.truncated) lines.unshift('(older decisions omitted; narrow with --since, --runner or --card, or raise --limit)');
  return lines.join('\n') || 'No claim decisions recorded in this window.';
}

// AGT-4768: the goal routes of the fake Studio, with the state machines, revisions and
// error codes of the goal API contract. Every write bumps the revision of the goal it changes.

const MOVES = {
  outcome: { proposed: ['active', 'dropped'], active: ['achieved', 'dropped'], achieved: ['closed'] },
  guardrail: { defined: ['healthy'], healthy: ['at-risk'], 'at-risk': ['healthy', 'breached'], breached: ['healthy'] },
};

function view(goal) {
  const outcome = goal.type === 'outcome';
  return {
    key: goal.key, type: goal.type, title: goal.title, state: goal.state, owner: goal.owner, contributors: goal.contributors ?? [],
    measure: outcome ? goal.measure ?? null : null, targetDate: outcome ? goal.targetDate ?? null : null,
    health: outcome && goal.state === 'active' ? goal.health ?? null : null, heldAs: outcome ? goal.heldAs ?? null : null,
    check: outcome ? null : goal.check ?? null, threshold: outcome ? null : goal.threshold ?? null,
    consequence: outcome ? null : goal.consequence ?? null, reviewDate: outcome ? null : goal.reviewDate ?? null,
    rank: outcome ? null : goal.rank ?? null, hardLimit: outcome ? false : goal.hardLimit === true,
    continuesOutcome: outcome ? null : goal.continuesOutcome ?? null,
    history: goal.history ?? [], lastStateChange: [...(goal.history ?? [])].reverse().find(entry => !entry.field) ?? null,
    documents: goal.documents ?? [], path: `docs/goals/${goal.key}.json`, revision: `rev-${goal.revision}`,
  };
}

export function seedGoals() {
  return [
    { key: 'DEMO-G1', type: 'guardrail', title: 'The software is secure', state: 'healthy', owner: 'security-officer',
      contributors: ['operations-warden', 'quality-lead'], check: { what: 'no open High finding older than 7 days', frequency: 'daily' },
      threshold: { value: '0 findings', status: 'proposed' }, consequence: 'Stop new feature work', rank: 1, hardLimit: true, revision: 1,
      history: [{ at: '2026-12-07T10:00:00Z', actor: 'Owner', reason: 'Seeded', from: null, to: 'defined' },
        { at: '2026-12-07T10:05:00Z', actor: 'Operator', reason: 'Check is green', from: 'defined', to: 'healthy' }],
      documents: [{ id: 'goal-dossier', key: 'DEMO-W3', title: 'Goal Dossier', status: 'accepted', entryPath: 'docs/goal-dossier/index.html' }] },
    { key: 'DEMO-G2', type: 'outcome', title: 'Restore takes one hour', state: 'achieved', owner: 'operations-warden',
      contributors: [], measure: 'restore drill duration', targetDate: '2026-12-31', revision: 1,
      history: [{ at: '2026-12-07T10:00:00Z', actor: 'Operator', reason: 'Proposed', from: null, to: 'proposed' }] },
    { key: 'DEMO-G3', type: 'outcome', title: 'Cards start within a minute', state: 'active', health: 'on-track',
      owner: 'reliability-engineer', contributors: ['chief-of-staff'], measure: 'p95 claim wait', targetDate: null, revision: 1, history: [] },
  ];
}

/**
 * The goal and Dossier-goal routes. `state` holds `goals` (internal records), `workbenches`
 * (catalogue items) and `governanceForbidden`. Returns true when it answered.
 */
export function goalRoutes(state, method, path, body, send) {
  const list = path.match(/^\/api\/projects\/([^/]+)\/goals$/);
  const one = path.match(/^\/api\/projects\/([^/]+)\/goals\/([^/]+)(\/move|\/continue-as-guardrail|\/governance|\/journal|\/milestones(?:\/[^/]+)*)?$/);
  const benches = path.match(/^\/api\/projects\/([^/]+)\/workbenches$/);
  const benchGoals = path.match(/^\/api\/projects\/([^/]+)\/workbenches\/([^/]+)\/goals$/);
  if (!list && !one && !benches && !benchGoals) return false;
  const refuse = (status, errorCode, error) => send(status, { success: false, errorCode, error, goal: null });
  const ok = (goal, extra = {}) => send(200, { success: true, errorCode: null, error: null, goal: view(goal), ...extra });
  const now = '2026-12-08T09:00:00Z';
  const actor = body?.actor ?? 'Operator';

  if (benches && method === 'GET')
    return send(200, { projectName: 'Demo App', includesHistory: true, count: state.workbenches.length, items: state.workbenches }), true;
  if (benchGoals && method === 'PUT') {
    const id = decodeURIComponent(benchGoals[2]);
    const bench = state.workbenches.find(item => item.id === id);
    if (!bench) return send(404, { success: false, errorCode: 'not-found', error: `No Dossier ${id}.` }), true;
    const unknown = (body?.goals ?? []).filter(key => !state.goals.some(goal => goal.key === key));
    if (unknown.length) return send(400, { success: false, errorCode: 'validation', error: `Unknown goal ${unknown.join(', ')}.` }), true;
    bench.goals = [...body.goals];
    return send(200, { success: true, errorCode: null, error: null, workbenchId: id, goals: bench.goals, revision: 'bench-2' }), true;
  }
  if (list && method === 'GET') {
    const goals = state.goals.map(view);
    const items = [...goals.filter(goal => goal.type === 'guardrail').sort((a, b) => a.rank - b.rank), ...goals.filter(goal => goal.type === 'outcome')];
    return send(200, { projectName: 'Demo App', folder: 'docs/goals', count: items.length, items, invalid: state.invalid ?? [] }), true;
  }
  if (list && method === 'POST') {
    if (!['outcome', 'guardrail'].includes(body?.type) || !body?.title || !body?.owner)
      return refuse(400, 'validation', 'type, title and owner are required.'), true;
    if (body.type === 'guardrail' && state.goals.some(goal => goal.rank === body.rank))
      return refuse(409, 'rank-taken', `Rank ${body.rank} is taken.`), true;
    const number = Math.max(0, ...state.goals.map(goal => Number(goal.key.split('-G')[1]))) + 1;
    const guardrail = body.type === 'guardrail';
    const goal = { key: `DEMO-G${number}`, type: body.type, title: body.title, owner: body.owner, contributors: body.contributors ?? [],
      state: guardrail ? 'defined' : 'proposed', measure: body.measure, targetDate: body.targetDate, revision: 1,
      check: guardrail ? { what: body.checkWhat, frequency: body.checkFrequency } : null,
      threshold: guardrail ? { value: body.threshold, status: 'proposed' } : null, consequence: body.consequence,
      reviewDate: body.reviewDate, rank: body.rank, hardLimit: body.hardLimit === true,
      history: [{ at: now, actor, reason: body.reason ?? 'Created', from: null, to: guardrail ? 'defined' : 'proposed' }] };
    state.goals.push(goal);
    return ok(goal), true;
  }
  const key = decodeURIComponent(one[2]);
  const goal = state.goals.find(item => item.key.toLowerCase() === key.toLowerCase());
  if (!goal) return refuse(404, 'not-found', `No goal ${key}.`), true;
  const rest = one[3] ?? '';
  if (method === 'GET' && rest === '') return send(200, view(goal)), true;
  if (body?.expectedRevision && body.expectedRevision !== `rev-${goal.revision}`)
    return refuse(409, 'stale-revision', `Revision ${body.expectedRevision} is stale; the goal is at rev-${goal.revision}.`), true;
  if (rest.startsWith('/milestones')) { goal.revision += 1; return ok(goal), true; }
  if (method === 'POST' && rest === '/journal') {
    if (body?.kind !== 'operator')
      return send(403, { errorCode: 'team-lead-report-platform-only', error: 'Team-lead reports come from the team member publication path.' }), true;
    if (!body.text || body.text.length > 4000) return send(400, { errorCode: 'validation', error: 'text must be 1 to 4000 characters.' }), true;
    state.journal = [...(state.journal ?? []), body];
    const id = `entry:${String(state.journal.length).padStart(12, '0')}`;
    return send(200, { entry: { id, at: now, author: 'client:studio-op', authorKind: 'operator', kind: 'operator',
      text: body.text, refs: body.refs ?? [] }, activityLogged: true }), true;
  }
  if (method === 'PUT' && rest === '') {
    for (const field of ['title', 'owner', 'contributors', 'measure', 'targetDate', 'health', 'consequence', 'reviewDate'])
      if (body[field] !== undefined) goal[field] = body[field];
    if (body.checkWhat !== undefined || body.checkFrequency !== undefined)
      goal.check = { what: body.checkWhat ?? goal.check?.what, frequency: body.checkFrequency ?? goal.check?.frequency };
    if (body.threshold !== undefined) goal.threshold = { value: body.threshold, status: 'proposed' };
    goal.revision += 1;
    return ok(goal), true;
  }
  if (method === 'POST' && rest === '/move') {
    if (!(MOVES[goal.type][goal.state] ?? []).includes(body?.to))
      return refuse(409, 'invalid-transition', `${goal.key} cannot move from ${goal.state} to ${body?.to}.`), true;
    goal.history = [...(goal.history ?? []), { at: now, actor, reason: body.reason, from: goal.state, to: body.to }];
    goal.state = body.to;
    goal.revision += 1;
    return ok(goal), true;
  }
  if (method === 'PUT' && rest === '/governance') {
    if (state.governanceForbidden)
      return send(403, { error: 'permission-denied', message: 'Only the Owner changes rank, hard limit and thresholds.' }), true;
    if (body.rank !== undefined && state.goals.some(other => other !== goal && other.rank === body.rank))
      return refuse(409, 'rank-taken', `Rank ${body.rank} is taken.`), true;
    const entry = (field, from, to) => ({ at: now, actor, reason: body.reason, from: String(from), to: String(to), field });
    if (body.rank !== undefined) { goal.history.push(entry('rank', goal.rank, body.rank)); goal.rank = body.rank; }
    if (body.hardLimit !== undefined) { goal.history.push(entry('hardLimit', goal.hardLimit, body.hardLimit)); goal.hardLimit = body.hardLimit; }
    if (body.confirmThreshold) { goal.history.push(entry('threshold', 'proposed', 'confirmed')); goal.threshold.status = 'confirmed'; }
    goal.revision += 1;
    return ok(goal), true;
  }
  if (method === 'POST' && rest === '/continue-as-guardrail') {
    if (goal.type !== 'outcome' || goal.state !== 'achieved' || goal.heldAs)
      return refuse(409, 'invalid-transition', `${goal.key} is not an achieved Outcome without a Guardrail.`), true;
    const number = Math.max(0, ...state.goals.map(item => Number(item.key.split('-G')[1]))) + 1;
    const guardrail = { key: `DEMO-G${number}`, type: 'guardrail', title: body.title ?? goal.title, owner: goal.owner,
      contributors: goal.contributors, state: 'defined', check: { what: body.checkWhat, frequency: body.checkFrequency },
      threshold: { value: body.threshold, status: 'proposed' }, consequence: body.consequence, reviewDate: body.reviewDate,
      rank: body.rank, hardLimit: body.hardLimit === true, continuesOutcome: goal.key, revision: 1,
      history: [{ at: now, actor, reason: body.reason, from: null, to: 'defined' }] };
    state.goals.push(guardrail);
    goal.heldAs = guardrail.key;
    goal.revision += 1;
    return send(200, { success: true, errorCode: null, error: null, goal: view(guardrail), outcome: view(goal) }), true;
  }
  return send(405, { error: 'method-not-allowed' }), true;
}

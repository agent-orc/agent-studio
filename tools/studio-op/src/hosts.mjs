// AGT-4781: every runner identity with slots, load gate, threshold and model acceptance,
// the central claim load threshold, and runner names for every host command.
import { usage } from './args.mjs';
import { EXIT } from './exit-codes.mjs';
import { OperationError } from './studio.mjs';

const enc = encodeURIComponent;
const same = (left, right) => String(left ?? '').toLowerCase() === String(right ?? '').toLowerCase();
const THRESHOLD = { min: 0.1, max: 100 };
const CLIS = ['claude', 'codex', 'copilot', 'gemini'];

/** Reads that a Studio without the route, or a reader without its permission, cannot serve: the command goes on without them. */
const optional = promise => promise.catch(error => {
  if ([403, 404].includes(error.status)) return null;
  throw error;
});

/** Runner identities: enrolled runner ids, or identities a runner daemon reported from; never people or retired ones. */
function isRunner(identity, known) {
  if (identity.kind === 'retired' || identity.identityFileError) return false;
  return known.has(String(identity.id).toLowerCase()) || /^runner_[0-9a-f]{32}$/.test(identity.id ?? '')
    || identity.runnerDaemonState != null;
}

/**
 * The runner identity a host command names: its id, or its display name. A
 * Studio whose identity list is not readable takes the argument as the id.
 */
export async function resolveRunner(ctx, name) {
  if (!name) throw usage('missing-argument', 'Name the runner, for example kori-coding, or its id.');
  const identities = await optional(ctx.client.request('GET', '/api/clients'));
  if (!Array.isArray(identities)) return { id: name, name, identity: null };
  // An exact id names any identity; a name only a live one.
  const byId = identities.find(identity => same(identity.id, name));
  const live = identities.filter(identity => identity.kind !== 'retired' && !identity.identityFileError);
  if (byId) return { id: byId.id, name: byId.displayName ?? byId.id, identity: byId };
  const byName = live.filter(identity => same(identity.displayName, name));
  if (byName.length === 1) return { id: byName[0].id, name: byName[0].displayName, identity: byName[0] };
  if (byName.length > 1)
    throw new OperationError('runner-name-ambiguous',
      `${byName.length} runner identities are named ${name}: ${byName.map(identity => identity.id).join(', ')}. Name the id.`,
      { exitCode: EXIT.USAGE });
  throw new OperationError('runner-not-found', `No runner identity is named ${name}. Read studio-op hosts for the names.`,
    { exitCode: EXIT.NOT_FOUND });
}

/** Joins /api/clients, the coding capacity read and /api/operator/hosts into one block per runner identity. */
export async function readHosts(ctx) {
  const [identities, capacity, hosts] = await Promise.all([
    ctx.client.request('GET', '/api/clients'),
    optional(ctx.client.request('GET', '/api/operator/coding-capacity')),
    optional(ctx.client.request('GET', '/api/operator/hosts')),
  ]);
  const roles = hosts?.runners ?? [];
  const allocations = capacity?.fleet?.allocations ?? [];
  const slotsOf = capacity?.fleet?.runners ?? [];
  const known = new Set([...roles.map(role => role.runnerId), ...allocations.map(row => row.runnerId)]
    .map(id => String(id).toLowerCase()));
  const listed = (Array.isArray(identities) ? identities : []).filter(identity => isRunner(identity, known));
  const ids = new Set(listed.map(identity => String(identity.id).toLowerCase()));
  // A role the registry knows without a readable identity still shows.
  const orphans = roles.filter(role => !ids.has(String(role.runnerId).toLowerCase()))
    .map(role => ({ id: role.runnerId, displayName: role.name }));
  const now = Date.parse(hosts?.observedAtUtc ?? '') || Date.now();
  const runners = [...listed, ...orphans].map(identity => {
    const role = roles.find(item => same(item.runnerId, identity.id)) ?? null;
    const allocation = allocations.find(item => same(item.runnerId, identity.id)) ?? null;
    const coding = slotsOf.find(item => same(item.runnerId, identity.id)) ?? null;
    const heartbeat = role?.lastSeenAt ?? identity.lastSeenAt ?? null;
    const central = identity.runnerClaimMaxLoadPerCore ?? role?.centralClaimMaxLoadPerCore ?? null;
    const gate = role?.loadGate ?? null;
    return {
      name: identity.displayName ?? role?.name ?? identity.id,
      id: identity.id,
      kind: role?.kind ?? (allocation || coding ? 'coding' : 'unknown'),
      hostId: role?.hostId ?? null,
      mode: identity.retireRequestedAt ? 'retiring' : identity.drainRequestedAt ? 'drained' : role?.claimHold ? 'held'
        : (identity.codingPause ?? role?.codingPause) ? 'paused' : 'admitting',
      claimHold: role?.claimHold ?? null,
      codingPause: identity.codingPause ?? role?.codingPause ?? null,
      drainRequestedAt: identity.drainRequestedAt ?? null,
      lastHeartbeatAt: heartbeat,
      heartbeatAgeSeconds: heartbeat ? Math.max(0, Math.round((now - Date.parse(heartbeat)) / 1000)) : null,
      slots: {
        used: coding?.usedSlots ?? role?.activeSlots ?? identity.runnerActiveSlots ?? null,
        configured: allocation?.configuredSlots ?? coding?.totalSlots ?? identity.runnerDesiredMaxParallelism
          ?? role?.roleMaxParallelism ?? null,
        bootstrap: allocation?.bootstrapSlots ?? null,
        adopted: allocation?.adoptedSlots ?? identity.runnerEffectiveMaxParallelism ?? null,
        state: allocation?.state ?? null,
      },
      loadGate: gate && gate.state ? { state: gate.state, loadPerCore: gate.loadPerCore, threshold: gate.threshold,
        thresholdSource: gate.thresholdSource ?? null, since: gate.since ?? null, sustainedSeconds: gate.sustainedSeconds ?? null,
        observedAt: gate.observedAt ?? null }
        : { state: null, loadPerCore: gate?.loadPerCore ?? null, threshold: null, thresholdSource: null, since: null,
          sustainedSeconds: null, observedAt: gate?.observedAt ?? null },
      threshold: { central, reported: gate?.threshold ?? null,
        pending: central != null && gate?.threshold != null && Math.abs(central - gate.threshold) > 1e-9 },
      acceptance: (role?.acceptance ?? []).map(item => ({ ...item,
        ageSeconds: item.probedAt ? Math.max(0, Math.round((now - Date.parse(item.probedAt)) / 1000)) : null })),
    };
  }).sort((left, right) => String(left.name).localeCompare(String(right.name)));
  return { observedAtUtc: new Date(now).toISOString(), runners,
    sources: { clients: true, codingCapacity: capacity !== null, hosts: hosts !== null } };
}

function age(seconds) {
  if (seconds == null) return 'unknown';
  if (seconds < 120) return `${seconds} s ago`;
  if (seconds < 7200) return `${Math.round(seconds / 60)} min ago`;
  if (seconds < 172800) return `${Math.round(seconds / 3600)} h ago`;
  return `${Math.round(seconds / 86400)} d ago`;
}

const fixed = value => value == null ? '?' : Number(value).toFixed(2);

function slotsText(slots) {
  if (slots.used == null && slots.configured == null) return 'not reported';
  const parts = [slots.bootstrap != null && `bootstrap ${slots.bootstrap}`, slots.adopted != null && `adopted ${slots.adopted}`,
    slots.state && slots.state !== 'adopted' && slots.state].filter(Boolean);
  return `${slots.used ?? '?'} used of ${slots.configured ?? '?'} configured${parts.length ? ` (${parts.join(', ')})` : ''}`;
}

function gateText(runner) {
  const gate = runner.loadGate;
  const central = runner.threshold.central;
  const pending = runner.threshold.pending ? `; central ${fixed(central)} not adopted yet` : '';
  if (!gate.state) {
    const load = gate.loadPerCore != null ? `load ${fixed(gate.loadPerCore)} per core, ` : '';
    return `not reported by this runner (${load}central threshold ${central == null ? 'none' : fixed(central)})`;
  }
  const source = gate.thresholdSource ? ` (${gate.thresholdSource})` : '';
  const since = gate.since ? ` since ${gate.since}` : '';
  return `${gate.state}${since}: ${fixed(gate.loadPerCore)} per core, threshold ${fixed(gate.threshold)}${source}${pending}`;
}

/** One line per probed model; models never probed for this login fold into one line per CLI. */
function acceptanceLines(acceptance) {
  if (!acceptance.length) return ['no model acceptance reported'];
  const probed = acceptance.filter(item => item.probedAt || item.status !== 'unknown');
  const unprobed = new Map();
  for (const item of acceptance.filter(item => !probed.includes(item)))
    unprobed.set(item.cli, [...(unprobed.get(item.cli) ?? []), item.model]);
  return [
    ...probed.map(item => `${item.cli}/${item.model} ${item.status}, probed ${item.probedAt ? age(item.ageSeconds) : 'unknown'}`
      + `${item.status !== 'ready' && item.detail ? `: ${item.detail}` : ''}`),
    ...[...unprobed].map(([cli, models]) => `${cli}: ${models.length} model${models.length === 1 ? '' : 's'} not probed yet`
      + ` (${models.join(', ')})`),
  ];
}

export function hostsText(data) {
  if (!data.runners.length) return 'No runner identity.';
  const blocks = data.runners.map(runner => {
    const heartbeat = runner.lastHeartbeatAt ? `heartbeat ${runner.lastHeartbeatAt} (${age(runner.heartbeatAgeSeconds)})` : 'no heartbeat';
    const since = runner.mode === 'held' ? runner.claimHold?.since
      : runner.mode === 'paused' ? runner.codingPause.startedAt : runner.drainRequestedAt;
    const mode = since ? `${runner.mode} since ${since}` : runner.mode;
    const acceptance = acceptanceLines(runner.acceptance)
      .map((line, index) => `  ${index ? '           ' : 'accepts    '}${line}`);
    return [
      `${runner.name} ${runner.id} ${runner.kind}, ${mode}, ${heartbeat}`,
      `  slots      ${slotsText(runner.slots)}`,
      `  load gate  ${gateText(runner)}`,
      ...(runner.claimHold ? [`  claim hold ${runner.claimHold.code}: ${runner.claimHold.reason}`] : []),
      ...pauseLines(runner.codingPause),
      ...acceptance,
    ].join('\n');
  });
  const missing = [!data.sources.hosts && 'load gate and acceptance (no /api/operator/hosts on this Studio)',
    !data.sources.codingCapacity && 'coding slots (coding capacity not readable)'].filter(Boolean);
  return [...blocks, ...(missing.length ? [`Not shown: ${missing.join('; ')}.`] : [])].join('\n\n');
}

/** AGT-5478: the pause after failed preparations: what it allows now, its reason, its end and the cards that failed. */
function pauseLines(pause) {
  if (!pause) return [];
  const now = pause.state === 'tests-card' ? `tests ${pause.testCard}` : pause.state === 'awaits-card' ? 'gets one card next'
    : `no new coding work until ${pause.endsAt}`;
  return [`  paused     ${now}: ${pause.reason}`,
    ...pause.cards.map(card => `             ${card.taskKey} failed at ${card.failedAt}: ${card.reason}`)];
}

function threshold(value) {
  if (value === 'default') return null;
  const number = Number(value);
  if (!/^\d+(\.\d+)?$/.test(String(value)) || number < THRESHOLD.min || number > THRESHOLD.max)
    throw usage('invalid-option', `--load-threshold takes load per core from ${THRESHOLD.min} to ${THRESHOLD.max}, or default.`);
  return number;
}

const runnerArgument = (positionals, verb) => {
  if (positionals.length !== 1) throw usage('missing-argument', `Name one runner: studio-op host ${verb} <name-or-id>.`);
  return positionals[0];
};

export const hostCommands = {
  hosts: {
    summary: 'Every runner identity: kind, mode, heartbeat, slots, load gate with threshold, model acceptance.',
    spec: {},
    async run(ctx, positionals) {
      if (positionals.length) throw usage('unexpected-argument', 'hosts takes no arguments.');
      const data = await readHosts(ctx);
      return { data, text: hostsText(data) };
    },
  },

  // AGT-3647: the deploy drain of one runner identity (host.drain / host.resume).
  'host drain': {
    summary: 'Stop one runner identity from claiming new runs and reviews; running work finishes.',
    spec: {},
    async run(ctx, positionals) {
      const runner = await resolveRunner(ctx, runnerArgument(positionals, 'drain'));
      const answer = await ctx.client.request('POST', `/api/clients/${enc(runner.id)}/drain`);
      return { data: { clientId: runner.id, name: runner.name, draining: true, identity: answer },
        text: `${runner.name} (${runner.id}) drains: no new claims; running work finishes. Poll studio-op host status ${runner.name}.` };
    },
  },

  'host status': {
    summary: 'Drain state of one runner identity and the leased attempts it still runs.',
    spec: {},
    async run(ctx, positionals) {
      const runner = await resolveRunner(ctx, runnerArgument(positionals, 'status'));
      const status = await ctx.client.request('GET', `/api/clients/${enc(runner.id)}/drain-status`);
      const hold = status.claimHold;
      const mode = status.drained ? 'drained' : status.draining ? 'draining' : hold ? 'held'
        : status.codingPause ? 'paused' : 'admitting';
      return { data: { ...status, name: runner.name }, text: [
        `${runner.name} (${runner.id}): ${mode}`,
        ...(hold ? [`  claim hold ${hold.code} since ${hold.since}: ${hold.reason}`] : []),
        ...pauseLines(status.codingPause),
        ...(status.running ?? []).map(item => `  running ${item.kind} ${item.taskKey} ${item.attemptId} since ${item.acquiredAt}`),
      ].join('\n') };
    },
  },

  'host resume': {
    summary: 'Lift the drain or the preparation pause of one runner identity so it claims again.',
    spec: {},
    async run(ctx, positionals) {
      const runner = await resolveRunner(ctx, runnerArgument(positionals, 'resume'));
      const answer = await ctx.client.request('POST', `/api/clients/${enc(runner.id)}/resume`);
      return { data: { clientId: runner.id, name: runner.name, admitting: true, identity: answer },
        text: `${runner.name} (${runner.id}) admits new claims again.` };
    },
  },

  'host set': {
    summary: 'Set the claim load threshold of one runner centrally (--load-threshold X, or default for its bootstrap value).',
    spec: { loadThreshold: 'string' },
    async run(ctx, positionals, options) {
      const name = runnerArgument(positionals, 'set');
      if (options.loadThreshold === undefined)
        throw usage('missing-option', 'host set needs --load-threshold <load per core> or --load-threshold default.');
      const value = threshold(options.loadThreshold);
      const runner = await resolveRunner(ctx, name);
      const body = value === null ? { clearClaimMaxLoadPerCore: true } : { claimMaxLoadPerCore: value };
      let answer;
      try { answer = await ctx.client.request('PUT', `/api/clients/${enc(runner.id)}/runner-capacity`, { body }); }
      catch (error) {
        if (error.status !== 403) throw error;
        throw new OperationError(error.code,
          `${error.message} The load threshold has the authority of the runner's slots (workspace.settings.write); `
          + 'ask the Owner, or use a credential that may change runner capacity.',
          { exitCode: error.exitCode, status: error.status, body: error.body });
      }
      const central = answer?.runnerClaimMaxLoadPerCore ?? null;
      return { data: { clientId: runner.id, name: runner.name, claimMaxLoadPerCore: central, identity: answer },
        text: central === null
          ? `${runner.name} (${runner.id}): no central load threshold; the runner uses its bootstrap RUNNER_CLAIM_MAX_LOAD_PER_CORE.`
          : `${runner.name} (${runner.id}): claim load threshold ${fixed(central)} per core (central). `
            + 'The running daemon applies it on its next poll or capability advertisement; read studio-op hosts.' };
    },
  },

  'host reprobe': {
    summary: 'Ask one runner to re-probe one capability (--capability KEY, or --cli NAME for its provider sign-in).',
    spec: { capability: 'string', cli: 'string' },
    async run(ctx, positionals, options) {
      const name = runnerArgument(positionals, 'reprobe');
      if (Boolean(options.capability) === Boolean(options.cli))
        throw usage('missing-option', 'Give --capability <key> or --cli <name>, for example --cli claude.');
      if (options.cli && !CLIS.includes(options.cli)) throw usage('invalid-option', `--cli must be ${CLIS.join(', ')}.`);
      const capability = options.capability ?? `provider-auth:${options.cli}`;
      const runner = await resolveRunner(ctx, name);
      const answer = await ctx.client.request('POST', `/api/clients/${enc(runner.id)}/capabilities/reprobe`,
        { body: { capability } });
      return { data: { clientId: runner.id, name: runner.name, capability, answer },
        text: `${runner.name} (${runner.id}): re-probe of ${capability} requested; the runner refreshes it on its next claim `
          + 'answer and advertises the result. Read studio-op hosts after a minute.' };
    },
  },
};

import { submitBatch } from './batches.mjs';
import fs from 'node:fs';
import { evaluateAcceptance } from './accept-policy.mjs';
import { positiveInteger, required, usage } from './args.mjs';
import { credentialStatus, describeToken, inspectCredential, isTokenShaped } from './credential.mjs';
import { ARTICLE_KINDS, MAX_BODY_BYTES, articlePath, parseArticle, parseSource, scopeOf, slugOf } from './magazine.mjs';
import { EXIT } from './exit-codes.mjs';
import { OperationError, failure } from './studio.mjs';
import { login } from './login.mjs';
import { serveAgent } from './agent.mjs';
import { watchDecisions } from './watch.mjs';

const enc = encodeURIComponent;
const MAX_TEXT_BYTES = 256 * 1024;
const LOG_KINDS = ['observed', 'decided', 'did', 'handoff'];
const CONTINUE_MODES = ['continue', 'steer', 'extend'];
const CLI_TYPES = ['claude', 'codex', 'copilot', 'gemini'];
const PREFLIGHTS = ['restart', 'deploy'];
// Acceptance is its own operation (OA-D5), and archiving stays with the Owner.
const ACCEPTED_LANES = ['6-completed', '5-completed', 'completed', 'done', 'accepted', 'rejected'];
// AGT-4743: archiving is routine for the operator role; it needs a one-line reason.
const ARCHIVE_LANES = ['7-archive', 'archive', 'archived'];
const ARCHIVE_REASON = { min: 8, max: 500 };

function archiveReason(options) {
  const reason = options.reason === undefined ? undefined : checkedText(options.reason, 'reason').trim();
  if (!reason || reason.length < ARCHIVE_REASON.min || reason.length > ARCHIVE_REASON.max || /[\r\n]/.test(reason))
    throw usage('archive-reason-required',
      `Archiving needs --reason with one line of ${ARCHIVE_REASON.min} to ${ARCHIVE_REASON.max} characters; Studio records it on the card and in the operator log.`);
  return reason;
}

/** Routes an operator credential never calls; Studio refuses them (security overview). */
const REFUSED_ROUTES = [
  '/api/auth/* (access, tokens, sessions; own bound-session status and device renewal are exceptions)',
  '/api/v1/* (Task Server plane)',
  'Runner service routes',
  'SignalR hubs (/hubs/*)',
  'installation-wide settings writes',
];

/** What stays with the Owner (Dossier "What stays with the owner", security model; Owner decision 06.12.2026). */
const OWNER_KEEPS = [
  'credentials: CLI logins, provider keys, GitHub App, SSH keys, secret values',
  'consent clicks: device-code and OAuth approvals, provider terms',
  'installation-wide settings: access, roles, tokens, confirmation levels, retention',
  'confirmations: operations at level click or second-factor, break-glass, kill switch',
  'product decisions: decision cards, Dossier acceptance, cards whose evidence is not green',
];

/** Where the Owner changes what an operation asks (AGT-4747). */
const LEVEL_SWITCH = 'Settings > Access > Confirmation levels';

/** The operations that wait for the Owner, by level, from GET /api/operator/access. */
function askedOperations(access) {
  const levels = Array.isArray(access?.levels) ? access.levels : [];
  return ['click', 'second-factor'].map(level => ({ level,
    operations: levels.filter(entry => entry.level === level).map(entry => entry.operation) }));
}

function readText(file, flag, maxBytes = MAX_TEXT_BYTES) {
  let text;
  try {
    if (fs.statSync(file).size > maxBytes) throw usage('text-file-too-large', `--${flag} is larger than ${Math.round(maxBytes / 1024)} KB.`);
    text = fs.readFileSync(file, 'utf8');
  } catch (error) {
    if (error instanceof OperationError) throw error;
    throw usage('text-file-unreadable', `Cannot read --${flag} ${file} (${error.code}).`);
  }
  return checkedText(text, flag);
}

/** Text studio-op sends is stored by Studio; a token-shaped value never leaves this machine. */
function checkedText(text, flag) {
  if (isTokenShaped(text))
    throw usage('token-in-content', `--${flag} contains a token-shaped value. Remove it; if it is a real token, ask the Owner to revoke it.`);
  return text;
}

function cardPath(card, rest = '') {
  return `/api/tasks/${enc(card)}${rest}`;
}

/**
 * Guardrail "Not collide with the chat" (OA-D3 C): every card write takes or
 * renews the card's attention lease and sends the revision it returned, so a
 * stale write is refused with 412 and an Owner action always wins.
 */
export async function cardWrite(ctx, card, project, method, rest, body) {
  const query = { project };
  const attention = await ctx.client.request('POST', cardPath(card, '/attention'), { query });
  return ctx.client.request(method, cardPath(card, rest), { query, body, headers: { 'If-Match': attention.revision } });
}

const WARMING_RETRIES = 20;
const WARMING_DELAY_MS = 500;

/**
 * Reads a card. Right after a create or a restart the route may answer 202
 * `task-index-warming` without the card; that answer is never judged, the
 * read is repeated for a bounded time instead.
 */
export async function readCard(ctx, card, project) {
  for (let attempt = 0; ; attempt++) {
    const answer = await ctx.client.send('GET', cardPath(card), { query: { project } });
    if (answer.status === 202 && answer.body?.reason === 'task-index-warming') {
      if (attempt >= WARMING_RETRIES)
        throw new OperationError('task-index-warming', `Studio is still indexing cards; ${card} could not be read yet.`,
          { exitCode: EXIT.CONFLICT });
      await new Promise(resolve => setTimeout(resolve, WARMING_DELAY_MS));
      continue;
    }
    // The detail route wraps the card as `info` beside its prompt and history.
    if (answer.status >= 200 && answer.status < 300) return answer.body?.info ?? answer.body;
    throw failure('GET', cardPath(card), answer);
  }
}

export async function watchPathFor(ctx, project) {
  const paths = await ctx.client.request('GET', '/api/watch-paths');
  const match = (Array.isArray(paths) ? paths : []).find(entry =>
    String(entry.name).toLowerCase() === String(project).toLowerCase());
  if (!match) throw new OperationError('unknown-project', `No readable project is named "${project}".`, { exitCode: EXIT.NOT_FOUND });
  return match;
}

async function readableProjects(ctx) {
  const paths = await ctx.client.request('GET', '/api/watch-paths');
  return (Array.isArray(paths) ? paths : []).map(entry => entry.name).filter(Boolean);
}

function card1(positionals, what = 'card') {
  const [card] = positionals;
  if (!card) throw usage('missing-argument', `Name the ${what} key, for example DEMO-12.`);
  return card;
}

function lines(...parts) {
  return parts.flat().filter(part => part !== null && part !== undefined && part !== '').join('\n');
}

export const COMMANDS = {
  agent: {
    summary: 'Run the memory-only session signer under this OS user (login starts it automatically).',
    anonymous: true,
    spec: {},
    run: async ctx => {
      const agent = await serveAgent(ctx.configDir);
      return { data: { endpoint: agent.endpoint, keyThumbprint: agent.thumbprint }, text: `Signer listening at ${agent.endpoint}. Login starts its own session signer.` };
    },
  },
  login: {
    summary: 'Sign in from this terminal; the Owner confirms the code in Studio with a second factor.',
    spec: { agent: 'string', label: 'string', class: 'list', noQr: 'boolean', lifetime: 'string' },
    anonymous: true,
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'login takes no arguments. Use --agent <name>.');
      return login(ctx, options);
    },
  },

  'auth status': {
    summary: 'Show the credential file, the identity check and what stays with the Owner.',
    spec: {},
    local: true,
    async run(ctx) {
      const info = inspectCredential(ctx.home, ctx.config);
      const credential = { ...credentialStatus(info),
        ...(ctx.credential ? describeToken(ctx.credential.token) : { prefix: null, id: null }), origin: ctx.credential?.origin ?? null };
      const server = { url: ctx.url, reachable: false, authenticated: false, status: null, projects: [] };
      let exitCode = EXIT.OK;
      if (ctx.clientError) {
        server.error = ctx.clientError.code;
        exitCode = ctx.clientError.exitCode ?? EXIT.CREDENTIAL;
      } else {
        const probe = await ctx.client.send('GET', '/api/operator/decisions', { query: { limit: 1 } });
        server.reachable = true;
        server.status = probe.status;
        server.authenticated = probe.status >= 200 && probe.status < 300;
        if (server.authenticated) {
          server.actor = ctx.credential ? null : 'local profile (no credential)';
          try { server.projects = await readableProjects(ctx); }
          catch (error) { server.projectsError = error.code; }
        } else {
          exitCode = probe.status === 401 ? EXIT.CREDENTIAL : probe.status === 403 ? EXIT.FORBIDDEN : EXIT.FAILURE;
          server.error = probe.body?.error ?? `http-${probe.status}`;
        }
      }
      // AGT-4747: the role decides what is possible, the Owner's level what is asked.
      let access = null;
      if (server.authenticated && ctx.client) {
        const answer = await ctx.client.send('GET', '/api/operator/access');
        if (answer.status === 200) access = answer.body;
        else server.accessError = answer.body?.error ?? `http-${answer.status}`;
      }
      const asked = askedOperations(access);
      let session = null;
      if (credential.prefix === 'oas' && ctx.client) {
        const response = await ctx.client.send('GET', '/api/auth/operator-session/status');
        if (response.status === 200) session = response.body;
      }
      const bindingKind = session?.device?.bindingKind ?? 'unbound';
      const bindingLabel = bindingKind === 'tpm' || bindingKind === 'secure-enclave'
        ? `${bindingKind} (not yet verified on real hardware)` : bindingKind;
      const permissions = credential.ownerOnly === null ? 'permissions unknown'
        : credential.ownerOnly ? 'owner-only' : 'accessible to others';
      const fileStatus = credential.exists
        ? [credential.mode && `mode ${credential.mode}`, permissions,
          credential.ownedByUser === false && 'owned by another user'].filter(Boolean).join(', ')
        : 'missing';
      const data = { credential, server, session, access, asksOwner: asked, levelSwitch: access?.switch ?? LEVEL_SWITCH,
        refusedRoutes: REFUSED_ROUTES, ownerKeeps: OWNER_KEEPS, securityModel: 'docs/security-model/index.html' };
      return { exitCode, ok: exitCode === EXIT.OK, data, text: lines(
        `Studio:      ${ctx.url}`,
        `Credential:  ${credential.file} (${fileStatus})`,
        credential.prefix ? `Token:       ${credential.kind}, prefix ${credential.prefix}${credential.id ? `, id ${credential.id}` : ''}, bound to ${credential.origin}` : null,
        session ? `Chosen end:  ${session.chosenEnd ?? 'until revoked'}\nIdle end:    ${session.idleEnd ?? 'none'}\nBinding:     ${bindingLabel}` : null,
        `Server:      ${server.authenticated ? 'authenticated' : `not authenticated (${server.error ?? server.status})`}`,
        server.projects.length ? `Projects:    ${server.projects.join(', ')}` : null,
        access ? `Actor:       ${access.actor} (${access.kind})` : null,
        access ? `Role:        ${(access.roles ?? []).map(role => `${role.role} (${role.project ?? role.scope})`).join(', ') || 'none'}` : null,
        access ? asked.map(group => `Waits for the Owner at ${group.level}: ${group.operations.join(', ') || 'none'}`) : null,
        access ? `Everything else your role allows runs at once (level free). The Owner changes levels at ${access.switch ?? LEVEL_SWITCH}.` : null,
        'Refused to operator credentials:', REFUSED_ROUTES.map(item => `  - ${item}`),
        'Stays with the Owner:', OWNER_KEEPS.map(item => `  - ${item}`),
        'Security model: docs/security-model/index.html') };
    },
  },

  watch: {
    summary: 'Take the watcher lease, block until the first actionable decision event, exit with its class code.',
    spec: { session: 'string', takeOver: 'boolean', reason: 'string', after: 'string', fromStart: 'boolean', timeout: 'string' },
    async run(ctx, _positionals, options) {
      if (options.takeOver && !options.reason)
        throw usage('missing-option', '--take-over needs --reason; the take-over is audited.');
      if (options.after !== undefined && !/^\d+$/.test(options.after))
        throw usage('invalid-option', '--after must be a cursor from the decision stream.');
      const result = await watchDecisions({
        client: ctx.client, output: ctx.output, directory: ctx.configDir, session: options.session,
        takeOver: options.takeOver, reason: options.reason, after: options.after, fromStart: options.fromStart,
        timeoutSeconds: options.timeout ? positiveInteger(options.timeout, 'timeout', { max: 86_400 }) : null,
      });
      const event = result.event;
      return { exitCode: result.exitCode, data: { event: event ?? null, cursor: result.cursor ?? null,
        reason: result.reason, exitCode: result.exitCode },
        text: event ? lines(
          `${event.type}${event.project ? ` ${event.project}` : ''}${event.cardKey ? ` ${event.cardKey}` : ''}: ${event.reason ?? ''}`,
          event.suggestedOperations?.length ? `Suggested: ${event.suggestedOperations.join(', ')}` : null,
          (event.evidence ?? []).map(link => `Evidence:  ${link.label} ${link.href}`),
          `Cursor:    ${result.cursor}`) : `No decision event (${result.reason}).` };
    },
  },

  triage: {
    summary: 'Every batch flight, red or isolating member, pending push and next safe member operation.',
    spec: { project: 'string' },
    async run(ctx, _positionals, options) {
      const triage = await ctx.client.request('GET', '/api/operator/batch-triage');
      const projects = (triage.projects ?? []).filter(project =>
        !options.project || String(project.project).toLowerCase() === options.project.toLowerCase());
      return { data: { ...triage, projects }, text: lines(projects.length === 0 ? 'No readable project.' : null,
        projects.map(project => lines(
          `${project.project}: batch gate ${project.batchGateEnabled ? 'on' : 'off'}, plan ${planName(project.plan)}`,
          (project.flights ?? []).map(flight =>
            `  flight ${flight.batchId} ${flight.phase}${flight.isolating ? ' (isolating)' : ''}: ${(flight.memberKeys ?? []).join(', ')}`),
          (project.members ?? []).map(member =>
            `  member ${member.taskKey} ${member.status}${member.red ? ' red' : ''}${member.isolating ? ' isolating' : ''} -> ${member.nextOperation?.operation ?? 'wait'} (${member.nextOperation?.reason ?? ''})`),
          (project.pendingPushes ?? []).map(push =>
            `  pending push ${push.jobId} ${push.ageMinutes} min${push.overdue ? ' OVERDUE' : ''}: ${push.reason ?? ''}`)))) };
    },
  },

  eject: {
    summary: 'Eject a member from its batch flight (the only member action during isolation).',
    spec: { project: 'string' },
    async run(ctx, positionals, options) {
      const card = card1(positionals);
      const project = options.project ?? (await readCard(ctx, card)).projectName;
      const answer = await ctx.client.request('POST', `/api/projects/${enc(project)}/batch-gate/members/${enc(card)}/eject`);
      return { data: { card, project, answer }, text: `Eject of ${card} requested; the batch gate ejects it on its next pass.` };
    },
  },

  continue: {
    summary: "Send a continue, steer or extend round; Studio starts it from the card's latest result ref.",
    spec: { promptFile: 'string', mode: 'string', reason: 'string', baseRef: 'string', model: 'string', cli: 'string',
      thinking: 'string', project: 'string' },
    async run(ctx, positionals, options) {
      const card = card1(positionals);
      const prompt = readText(required(options, 'promptFile', 'prompt-file'), 'prompt-file');
      if (!prompt.trim()) throw usage('empty-prompt', 'The prompt file is empty.');
      const mode = options.mode ?? 'continue';
      if (!CONTINUE_MODES.includes(mode)) throw usage('invalid-option', `--mode must be ${CONTINUE_MODES.join(', ')}.`);
      if (options.cli && !CLI_TYPES.includes(options.cli)) throw usage('invalid-option', `--cli must be ${CLI_TYPES.join(', ')}.`);
      const answer = await cardWrite(ctx, card, options.project, 'POST', '/continue', {
        prompt, mode, reason: options.reason ? checkedText(options.reason, 'reason') : undefined,
        baseRef: options.baseRef, model: options.model, cliType: options.cli, thinkingLevel: options.thinking });
      return { data: { card, answer }, text: lines(
        `${mode} round for ${card}: ${answer?.status ?? 'sent'}`,
        answer?.base ? `Run base:  ${answer.base.ref} (${answer.base.source}) ${answer.base.sha ?? ''}` : 'Run base:  current checkout (no result ref applies)') };
    },
  },

  move: {
    summary: 'Move a card to another lane (not to the accepted lane; use accept). Archive needs --reason.',
    spec: { project: 'string', runIntent: 'string', reason: 'string' },
    async run(ctx, positionals, options) {
      const card = card1(positionals);
      let lane = positionals[1];
      if (!lane) throw usage('missing-argument', 'Name the target lane, for example 2-ready.');
      if (ACCEPTED_LANES.includes(lane.toLowerCase()))
        throw usage('use-accept', 'Acceptance is its own operation: run studio-op accept, which checks the evidence first.');
      const archive = ARCHIVE_LANES.includes(lane.toLowerCase());
      if (archive) lane = '7-archive';
      if (options.runIntent && !['revoke', 'steer'].includes(options.runIntent))
        throw usage('invalid-option', '--run-intent must be revoke or steer.');
      const reason = archive ? archiveReason(options)
        : options.reason !== undefined ? checkedText(options.reason, 'reason') : undefined;
      const answer = await cardWrite(ctx, card, options.project, 'POST', '/move',
        { targetState: lane, runIntent: options.runIntent, reason });
      return { data: { card, lane, answer }, text: `Moved ${card} to ${lane}.` };
    },
  },

  archive: {
    summary: 'Archive cards without unintegrated delivery with --reason; --batch submits protected cards for the Owner.',
    spec: { batch: 'string', project: 'string', source: 'string', reason: 'string', noWait: 'boolean' },
    async run(ctx, positionals, options) {
      if (options.batch) {
        if (positionals.length) throw usage('batch-required', 'Name cards with --reason, or use --batch <items.json>; not both.');
        return submitBatch(ctx, options, 'archive');
      }
      if (positionals.length === 0)
        throw usage('missing-argument', 'Name the cards, for example studio-op archive DEMO-12 DEMO-13 --reason "Never ran; superseded".');
      if (positionals.length > 100) throw usage('invalid-option', 'Archive up to 100 cards per command.');
      if (options.noWait) throw usage('invalid-option', '--no-wait applies to --batch only.');
      const reason = archiveReason(options);
      const results = [];
      for (const card of positionals) {
        try {
          await cardWrite(ctx, card, options.project, 'POST', '/move', { targetState: '7-archive', reason });
          results.push({ card, archived: true });
        } catch (error) {
          if (!(error instanceof OperationError)) throw error;
          results.push({ card, archived: false, error: error.code, exitCode: error.exitCode,
            message: error.body?.message ?? error.message, ownerRequested: error.body?.requested === true });
        }
      }
      const refused = results.filter(result => !result.archived);
      const text = lines(results.map(result => result.archived ? `${result.card}: archived`
        : `${result.card}: ${result.error}: ${result.message}`),
        refused.length === 0 ? `Archived ${results.length} of ${results.length} cards.`
          : `Archived ${results.length - refused.length} of ${results.length} cards; ${refused.length} not archived.`);
      // One refused card decides the exit code; the others are still archived and reported.
      return { data: { reason, results }, text, ok: refused.length === 0,
        exitCode: refused.length === 0 ? EXIT.OK : refused[0].exitCode ?? EXIT.FAILURE };
    },
  },

  accept: {
    summary: 'Accept a green card, or submit override items with --batch for Owner confirmation.',
    spec: { project: 'string', reason: 'string', batch: 'string', source: 'string', noWait: 'boolean' },
    async run(ctx, positionals, options) {
      if (options.batch) return submitBatch(ctx, options, 'accept');
      if (options.noWait) throw usage('invalid-option', '--no-wait applies to --batch only.');
      const card = card1(positionals);
      const subject = await readCard(ctx, card, options.project);
      // The dedicated route reads the review artifacts fresh, not the board's cached projection.
      const projection = await ctx.client.request('GET', cardPath(card, '/review-projection'),
        { query: { project: options.project ?? subject.projectName } });
      const verdict = evaluateAcceptance(subject, projection);
      if (!verdict.acceptable)
        throw new OperationError('accept-refused',
          `${card} stays with the Owner: ${verdict.reasons.map(reason => reason.code).join(', ')}.`,
          { exitCode: EXIT.ACCEPT_REFUSED, body: { card, reasons: verdict.reasons, evidence: verdict.evidence,
            detailText: verdict.reasons.map(reason => `  - ${reason.code}: ${reason.detail}`).join('\n') } });
      const project = options.project ?? subject.projectName;
      let answer;
      try { answer = await cardWrite(ctx, card, project, 'POST', '/move', { targetState: '6-completed' }); }
      catch (error) {
        // The server's own completion check found no current content verdict: the evidence is missing.
        if (error.code === 'completion-content-gap')
          throw new OperationError('accept-refused', `${card} stays with the Owner: evidence-missing (Studio refused the completion).`,
            { exitCode: EXIT.ACCEPT_REFUSED, body: { card, evidence: verdict.evidence,
              reasons: [{ code: 'evidence-missing', detail: error.body?.error ?? error.message }],
              detailText: `  - evidence-missing: ${error.body?.error ?? error.message}` } });
        throw error;
      }
      const evidence = verdict.evidence;
      let logEntry = null;
      let logError = null;
      try {
        logEntry = await ctx.client.request('POST', '/api/operator/log', { body: {
          project, kind: 'did', cardKeys: [subject.key ?? card], auditIds: [],
          text: checkedText(`Accepted ${subject.key ?? card} as the operator verdict (OA-D5): review ${evidence.attemptId} `
            + `outcome ${evidence.outcome}, build and tests ${evidence.buildTests}, no open decision.`
            + (options.reason ? ` ${options.reason}` : ''), 'reason') } });
      } catch (error) {
        logError = error.code;
        ctx.output.note(`Accepted, but the operator log entry failed (${error.code}). Append it with studio-op log append.`);
      }
      return { data: { card, accepted: true, evidence, answer, logEntry, logError },
        text: `Accepted ${card} as the operator verdict: review ${evidence.attemptId} ${evidence.outcome}, build and tests ${evidence.buildTests}.` };
    },
  },

  create: {
    summary: 'Create a card, in Ready with --ready.',
    spec: { ready: 'boolean', project: 'string', title: 'string', promptFile: 'string', type: 'string', cli: 'string',
      id: 'string' },
    async run(ctx, _positionals, options) {
      const project = required(options, 'project');
      const title = checkedText(required(options, 'title'), 'title');
      const prompt = options.promptFile ? readText(options.promptFile, 'prompt-file') : undefined;
      if (options.type && !['bug', 'feature', 'chore'].includes(options.type))
        throw usage('invalid-option', '--type must be bug, feature or chore.');
      if (options.cli && !CLI_TYPES.includes(options.cli)) throw usage('invalid-option', `--cli must be ${CLI_TYPES.join(', ')}.`);
      const target = await watchPathFor(ctx, project);
      const answer = await ctx.client.request('POST', '/api/tasks/', { body: {
        // The create route's `project` takes an id, short code or path, not a display
        // name, so the card goes to the readable project's resolved watch path.
        id: options.id, title, watchPath: target.path,
        targetState: options.ready ? '2-ready' : '0-backlog', promptMarkdown: prompt, taskType: options.type ?? 'chore',
        ...(options.cli ? { agent: options.cli, cliType: options.cli } : {}),
        creationSource: 'operator-agent', createdBy: 'studio-op' } });
      return { data: { project: target.name, lane: options.ready ? '2-ready' : '0-backlog', answer },
        text: `Created ${answer?.taskKey ?? answer?.key ?? answer?.id ?? 'card'} in ${options.ready ? '2-ready' : '0-backlog'} of ${target.name}.` };
    },
  },

  title: {
    summary: "Repair a card's title.",
    spec: { project: 'string', title: 'string' },
    async run(ctx, positionals, options) {
      const card = card1(positionals);
      const title = checkedText(options.title ?? positionals.slice(1).join(' '), 'title').trim();
      if (!title) throw usage('missing-argument', 'Give the new title.');
      const answer = await cardWrite(ctx, card, options.project, 'PUT', '/title', { title });
      return { data: { card, title, answer }, text: `Title of ${card}: ${title}` };
    },
  },

  capacity: {
    summary: 'Quota per CLI, active fallbacks, cards waiting on quota and routing pins.',
    spec: {},
    async run(ctx) {
      const capacity = await ctx.client.request('GET', '/api/operator/capacity');
      return { data: capacity, text: lines(
        (capacity.quota ?? []).map(item =>
          `quota ${item.cliType}: ${item.exhausted ? 'EXHAUSTED' : 'available'}${item.fresh ? '' : ' (cached, not fresh)'}`),
        (capacity.activeFallbacks ?? []).map(item =>
          `fallback ${item.cardKey ?? item.project ?? 'installation'}: ${item.sourceCli ?? ''}/${item.sourceModel ?? ''} -> ${item.targetCli ?? ''}/${item.targetModel ?? ''} (${item.reason}; ${item.settingKey})`),
        (capacity.waitingCards ?? []).map(item => `waiting ${item.cardKey} (${item.cliType}) until ${item.resetAt}: ${item.reason}`),
        (capacity.modelRoutingPins ?? []).map(pinLine),
        'Capacity read.') };
    },
  },

  backups: {
    summary: 'Installation backups: last good backup, age, restore verification, off-host copy and warnings.',
    spec: {},
    async run(ctx) {
      const backups = await ctx.client.request('GET', '/api/operator/backups');
      const good = backups.lastGood;
      return { data: backups, text: lines(
        `backups ${backups.state}${backups.running ? ' (running)' : ''}`,
        good ? `last good ${good.id} at ${good.createdAt}, ${backups.lastGoodAgeHours} h old, ${good.sizeBytes} bytes`
          : 'last good: none',
        backups.lastVerification
          ? `restore verification ${backups.lastVerification.outcome} at ${backups.lastVerification.at}`
          : 'restore verification: not run yet',
        `off-host ${backups.offHost?.kind ?? 'none'}: ${backups.offHost?.state ?? 'unknown'}`,
        // AGT-3734: archives at the target that this host does not know, and the last offline restore.
        backups.offHost?.listing?.state === 'listed'
          ? `off-host archives ${backups.offHost.listing.archiveCount}, unknown here ${backups.offHost.listing.notInCatalog.length}`
          : backups.offHost?.listing ? `off-host archives: ${backups.offHost.listing.state}` : [],
        backups.lastRestore
          ? `restored ${backups.lastRestore.backupId} (made ${backups.lastRestore.archiveCreatedAt}) at ${backups.lastRestore.restoredAt} by ${backups.lastRestore.restoredBy}; work after ${backups.lastRestore.archiveCreatedAt} is not here`
          : [],
        (backups.warnings ?? []).map(warning => `warning ${warning.code}: ${warning.message}`)) };
    },
  },

  security: {
    summary: 'The installation security view, read only: entries ranked by severity, what needs action soon, and their facts.',
    spec: { soon: 'boolean' },
    async run(ctx, _positionals, options) {
      const view = await ctx.client.request('GET', '/api/security/posture');
      const summary = view.summary ?? {};
      const shown = (view.findings ?? []).filter(finding => !options.soon || finding.actionSoon);
      // --soon narrows the findings in both outputs; the summary keeps the installation-wide counts.
      return { data: { ...view, findings: shown, soonOnly: Boolean(options.soon) }, text: lines(
        `Security: ${summary.total ?? 0} entries (${summary.critical ?? 0} critical, ${summary.high ?? 0} high, ${summary.medium ?? 0} medium, ${summary.low ?? 0} low, ${summary.info ?? 0} info); ${summary.actionSoon ?? 0} need action soon.`,
        shown.length === 0 ? (options.soon ? 'Nothing needs action soon.' : 'No security entries.') : null,
        shown.map(finding => `#${finding.rank} ${finding.severity} ${finding.score} ${finding.area}: ${finding.title}${finding.actionSoon ? ' [action soon]' : ''}${finding.dueAt ? ` (due ${finding.dueAt})` : ''}`),
        'The Owner changes credentials, second factors and the kill switch; the view only reads.') };
    },
  },

  routing: {
    summary: 'Show central model selection, or change a review step model for every project in scope (set-step).',
    spec: {},
    async run(ctx) {
      const policy = await ctx.client.send('GET', '/api/model-selection/policy');
      const capacity = await ctx.client.request('GET', '/api/operator/capacity');
      return { data: { centralPolicy: policy.status === 200 ? policy.body : null, centralPolicyStatus: policy.status,
        modelRoutingPins: capacity.modelRoutingPins ?? [] }, text: lines(
        `Short-step reserve: ${policy.body?.shortStepReservePoints ?? 'unknown'} percentage points`,
        policy.status === 200
          ? Object.entries(policy.body?.consumers ?? {}).map(([consumer, setting]) =>
            `central ${consumer}: ${setting?.primary?.cli ?? '?'}/${setting?.primary?.model ?? 'default'}`)
          : `central model selection policy: not readable (${policy.status})`,
        (capacity.modelRoutingPins ?? []).map(pinLine)) };
    },
  },

  'routing drill': {
    summary: 'Dry-run model switching with fake quotas; spends no model tokens.',
    spec: { project: 'string', pipelineType: 'string', dryRun: 'boolean' },
    async run(ctx, _positionals, options) {
      const data = await ctx.client.request('GET', '/api/model-selection/drill', {
        query: { project: options.project, pipelineType: options.pipelineType },
      });
      return { data, ok: data.passed, exitCode: data.passed ? EXIT.OK : EXIT.FAILURE,
        text: lines(`Routing drill: ${data.passed ? 'passed' : 'failed'} (dry run, no model tokens)`,
          `Short-step reserve: ${data.shortStepReservePoints} percentage points`,
          (data.cases ?? []).map(item => `${item.scenario} ${item.workClass}: ${item.selection.outcome} ${item.selection.route.cliType}/${item.selection.route.model}`),
          (data.missingEquivalence ?? []).map(item => `Missing equivalence: ${item.stepId ?? item.consumer} ${item.preferred.cliType}/${item.preferred.model}/${item.preferred.thinkingLevel ?? 'default'}`)) };
    },
  },

  'routing set-step': {
    summary: 'Preview a scoped route change for one future review step; routing apply runs it.',
    spec: { step: 'string', cli: 'string', model: 'string', thinking: 'string', pinMode: 'string',
      pipelineType: 'string', project: 'string', host: 'string' },
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'routing set-step takes options only.');
      return previewRoute(ctx, required(options, 'project'), {
        kind: 'review-step', target: required(options, 'step'), pipelineType: options.pipelineType ?? 'task',
        cli: required(options, 'cli'), model: options.model, thinking: options.thinking,
        pin: options.pinMode ?? 'preference', host: required(options, 'host'),
      });
    },
  },

  'routing receipt': {
    summary: 'Read a scoped route request and its review usage receipt.',
    spec: { project: 'string', attempt: 'string' },
    async run(ctx, [id, ...rest], options) {
      if (!id || rest.length) throw usage('missing-argument', 'routing receipt REQUEST --project PROJECT [--attempt ATTEMPT]');
      const data = await ctx.client.request('GET', `${routeRequests(required(options, 'project'))}/${enc(id)}`,
        { query: { reviewAttemptId: options.attempt } });
      const usage = data.usage;
      return { data, text: usage
        ? `${usage.stepId} requested ${usage.requestedCli}/${usage.requestedModel}, observed ${usage.observedCli}/${usage.observedModels.map(row => row.model).join(', ')}`
        : `Route request ${id} has no observed model usage for this review attempt.` };
    },
  },

  ...Object.fromEntries(['apply', 'extend', 'undo'].map(operation => [`routing ${operation}`, {
    summary: `${operation[0].toUpperCase()}${operation.slice(1)} a scoped route; at level click or second-factor redeem the Owner's approval with --approval.`,
    spec: { project: 'string', approval: 'string', attempt: 'string' },
    async run(ctx, [id, ...rest], options) {
      if (!id || rest.length || (operation === 'extend') !== Boolean(options.attempt))
        throw usage('missing-argument', `routing ${operation} REQUEST --project PROJECT${operation === 'extend' ? ' --attempt ATTEMPT' : ''}`);
      const path = `${routeRequests(required(options, 'project'))}/${enc(id)}`;
      const preview = await ctx.client.request('GET', path, { query: { reviewAttemptId: options.attempt } });
      const digest = preview[`${operation}Digest`];
      if (!digest) throw new OperationError('canary-evidence-unavailable',
        'The accepted review has no matching observed CLI and model usage for this request.', { exitCode: EXIT.CONFLICT });
      const { target, route } = preview.request;
      const data = await ctx.client.request('POST', `${path}/${operation}`, {
        body: { digest, target, route, reviewAttemptId: options.attempt ?? null },
        headers: options.approval ? { 'X-Operator-Approval': options.approval } : undefined,
      });
      return { data, text: `Route request ${id} ${data.status} (${operation}).` };
    },
  }])),

  // AGT-4760: only the Owner lifts a develop stop (level at least click, AGT-4747). Without --approval
  // Studio opens an approval request and prints its link; repeat with --approval APPROVAL, or use --wait.
  'post-merge lift-stop': {
    summary: 'Ask the Owner to lift a develop stop caused by an environment fault (redeem with --approval).',
    spec: { project: 'string', reason: 'string', run: 'string', approval: 'string' },
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'post-merge lift-stop takes options only.');
      const project = required(options, 'project');
      const reason = checkedText(required(options, 'reason'), 'reason');
      const data = await ctx.client.request('POST',
        `/api/projects/${enc(project)}/develop-check/lift-environment-stop`, {
          body: { reason, runId: options.run ?? null },
          headers: options.approval ? { 'X-Operator-Approval': options.approval } : undefined,
        });
      return { data, text: lines(
        `Develop stop of ${project} lifted: run ${data.runId} marked as an environment fault (approved by ${data.approvedBy ?? 'the Owner'}).`,
        'A fresh post-merge run of the current tip was requested on an eligible host.') };
    },
  },

  'post-merge run-again': {
    summary: 'Request a fresh post-merge run of the current develop tip, even when it has a receipt.',
    spec: { project: 'string', reason: 'string' },
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'post-merge run-again takes options only.');
      const project = required(options, 'project');
      const reason = checkedText(required(options, 'reason'), 'reason');
      const data = await ctx.client.request('POST', `/api/projects/${enc(project)}/develop-check/fresh-run`, { body: { reason } });
      return { data, text: `Fresh post-merge run of ${project} requested on ${String(data.tipSha ?? '').slice(0, 12)}.` };
    },
  },

  preflight: {
    summary: 'Check before a restart or deploy: pending pushes, publishing flights, cards mid-commit.',
    spec: {},
    async run(ctx, positionals) {
      const operation = positionals[0];
      if (!PREFLIGHTS.includes(operation)) throw usage('missing-argument', 'Run studio-op preflight restart or studio-op preflight deploy.');
      const answer = await ctx.client.send('GET', `/api/operator/preflight/${operation}`);
      if (answer.status === 409) throw blocked(operation, answer.body);
      if (answer.status < 200 || answer.status >= 300)
        throw failure('GET', `/api/operator/preflight/${operation}`, answer);
      return { data: answer.body, text: `Preflight ${operation}: clear (checked ${answer.body?.checkedAtUtc ?? 'now'}). Read it again right before acting.` };
    },
  },

  'deploy plan': {
    summary: 'An ordered, expiring server-first deploy plan: drain, Task Server, readiness, Engine, hosts.',
    spec: { targetVersion: 'string', window: 'string', operatorRequest: 'string' },
    async run(ctx, _positionals, options) {
      const targetVersion = required(options, 'targetVersion', 'target-version');
      const windowMinutes = options.window ? positiveInteger(options.window, 'window', { min: 5, max: 120 }) : 30;
      const operatorRequest = options.operatorRequest
        ? JSON.parse(readText(options.operatorRequest, 'operator-request')) : undefined;
      const answer = await ctx.client.send('POST', '/api/operator/deploy/plan', {
        body: { targetVersion, windowMinutes, operatorRequest },
      });
      if (answer.status === 409) throw blocked('deploy', answer.body);
      if (answer.status < 200 || answer.status >= 300)
        throw failure('POST', '/api/operator/deploy/plan', answer);
      const plan = answer.body;
      return { data: plan, text: lines(
        `Deploy plan ${plan.id ?? ''} from ${plan.currentVersion ?? '?'} to ${plan.targetVersion ?? targetVersion}, valid until ${plan.expiresAtUtc}:`,
        (plan.steps ?? []).map(step => `  ${step.order}. ${step.kind}${step.version ? ` ${step.version}` : ''}${step.protocolVersion ? ` (protocol ${step.protocolVersion})` : ''}${step.hosts?.length ? `: ${step.hosts.map(host => `${host.hostId} ${host.version}`).join(', ')}` : ''}`),
        (plan.evidenceGaps ?? []).map(gap => `  Evidence gap: ${gap}`),
        'A switch requires exact operator approval and a plan within its window.') };
    },
  },

  // AGT-3647: the deploy drain of one runner identity (host.drain / host.resume).
  'host drain': {
    summary: 'Stop one runner identity from claiming new runs and reviews; running work finishes.',
    spec: {},
    async run(ctx, positionals) {
      const client = positionals[0];
      if (!client) throw usage('missing-argument', 'Name the runner identity: studio-op host drain <client-id>.');
      const answer = await ctx.client.request('POST', `/api/clients/${enc(client)}/drain`);
      return { data: { clientId: client, draining: true, identity: answer },
        text: `${client} drains: no new claims; running work finishes. Poll studio-op host status ${client}.` };
    },
  },

  'host status': {
    summary: 'Drain state of one runner identity and the leased attempts it still runs.',
    spec: {},
    async run(ctx, positionals) {
      const client = positionals[0];
      if (!client) throw usage('missing-argument', 'Name the runner identity: studio-op host status <client-id>.');
      const status = await ctx.client.request('GET', `/api/clients/${enc(client)}/drain-status`);
      return { data: status, text: lines(
        `${client}: ${status.drained ? 'drained' : status.draining ? 'draining' : 'admitting'}`,
        (status.running ?? []).map(item => `  running ${item.kind} ${item.taskKey} ${item.attemptId} since ${item.acquiredAt}`)) };
    },
  },

  'host resume': {
    summary: 'Lift the drain of one runner identity so it claims again.',
    spec: {},
    async run(ctx, positionals) {
      const client = positionals[0];
      if (!client) throw usage('missing-argument', 'Name the runner identity: studio-op host resume <client-id>.');
      const answer = await ctx.client.request('POST', `/api/clients/${enc(client)}/resume`);
      return { data: { clientId: client, admitting: true, identity: answer }, text: `${client} admits new claims again.` };
    },
  },

  log: {
    summary: 'Read the operator log of a project.',
    spec: { project: 'string', after: 'string' },
    async run(ctx, _positionals, options) {
      if (options.after !== undefined && !/^\d+$/.test(options.after)) throw usage('invalid-option', '--after must be a cursor.');
      const answer = await ctx.client.request('GET', '/api/operator/log', { query: { project: options.project, after: options.after } });
      return { data: answer, text: lines((answer.entries ?? []).length === 0 ? 'No operator log entries.' : null,
        (answer.entries ?? []).map(entry =>
          `#${entry.cursor} ${entry.at ?? entry.time ?? ''} ${entry.project} ${entry.kind} ${entry.actor ?? ''}: ${entry.text}${entry.cardKeys?.length ? ` [${entry.cardKeys.join(', ')}]` : ''}`),
        `Cursor: ${answer.cursor}`) };
    },
  },

  'log append': {
    summary: 'Write down what was observed, decided or done, and why.',
    spec: { project: 'string', kind: 'string', text: 'string', textFile: 'string', card: 'list', audit: 'list' },
    async run(ctx, _positionals, options) {
      const project = required(options, 'project');
      const kind = required(options, 'kind');
      if (!LOG_KINDS.includes(kind)) throw usage('invalid-option', `--kind must be ${LOG_KINDS.join(', ')}.`);
      if (Boolean(options.text) === Boolean(options.textFile)) throw usage('missing-option', 'Give --text or --text-file.');
      const text = options.textFile ? readText(options.textFile, 'text-file') : checkedText(options.text, 'text');
      const entry = await ctx.client.request('POST', '/api/operator/log', { body: {
        project, kind, text, cardKeys: options.card ?? [], auditIds: options.audit ?? [] } });
      return { data: { entry }, text: `Logged #${entry?.cursor ?? '?'} (${kind}) in ${project}.` };
    },
  },

  'magazine publish': {
    summary: 'Publish or refresh a magazine article from a Markdown file with front matter.',
    spec: { scope: 'string', slug: 'string', persona: 'string' },
    async run(ctx, positionals, options) {
      const [file] = positionals;
      if (!file) throw usage('missing-argument', 'Name the article file, for example digest.md.');
      // The front matter may add a few KB to a body at the limit.
      const { fields, body } = parseArticle(readText(file, 'file', MAX_BODY_BYTES + 32 * 1024));
      const scope = scopeOf(options.scope ?? fields.scope);
      const slug = slugOf(options.slug ?? fields.slug);
      const bodyBytes = Buffer.byteLength(body, 'utf8');
      if (bodyBytes > MAX_BODY_BYTES)
        throw usage('magazine-body-too-large', `The body has ${bodyBytes} bytes; an article body holds at most ${MAX_BODY_BYTES} bytes (256 KiB).`);
      if (!fields.title) throw usage('front-matter-invalid', 'The front matter needs a title.');
      if (!ARTICLE_KINDS.includes(fields.kind)) throw usage('front-matter-invalid', `The kind is ${ARTICLE_KINDS.join(', ')}.`);
      const article = { title: fields.title, summary: fields.summary ?? '', kind: fields.kind, body,
        persona: options.persona ?? fields.persona ?? null, sources: (fields.sources ?? []).map(parseSource) };

      // Read the current revision first and send it, so one call refreshes the
      // article; a writer that came in between makes Studio answer 409.
      const route = articlePath(scope, slug);
      const current = await ctx.client.send('GET', route);
      let revision = null;
      if (current.status >= 200 && current.status < 300) revision = current.body?.currentRevision ?? current.body?.revision ?? null;
      else if (!(current.status === 404 && current.body?.error === 'magazine-article-not-found')) throw failure('GET', route, current);
      const answer = await ctx.client.request('PUT', route,
        { body: article, headers: revision === null ? {} : { 'If-Match': `"${revision}"` } });
      const created = revision === null;
      return { data: { scope: answer.scope, slug: answer.slug, revision: answer.revision, created, previousRevision: revision },
        text: `${created ? 'Published' : 'Refreshed'} ${answer.scope}/${answer.slug} at revision ${answer.revision}.` };
    },
  },
};

function planName(plan) {
  if (typeof plan === 'string') return plan;
  return plan?.decision ?? plan?.action ?? plan?.kind ?? 'see --json';
}

function pinLine(pin) {
  return `pin ${pin.project} ${pin.stepId ?? pin.consumer}: ${pin.cliType ?? 'any'}/${pin.model ?? 'default'} (${pin.pinMode})`;
}

function blocked(operation, body) {
  const blockers = body?.blockers ?? [];
  return new OperationError('preflight-blocked',
    `${operation} is blocked by ${blockers.length} blocker${blockers.length === 1 ? '' : 's'}: ${blockers.map(item => item.code).join(', ')}.`,
    { exitCode: EXIT.PREFLIGHT_BLOCKED, body: { operation, allowed: false, blockers,
      detailText: blockers.map(item => `  - ${item.code} ${item.project ?? ''} ${item.subject ?? ''}: ${item.detail ?? ''}`).join('\n') } });
}

const routeRequests = project => `/api/projects/${enc(project)}/operator-admission/route-change/requests`;

export async function previewRoute(ctx, project, body) {
  if (!CLI_TYPES.includes(body.cli)) throw usage('invalid-option', `CLI must be ${CLI_TYPES.join(', ')}.`);
  const data = await ctx.client.request('POST', routeRequests(project), { body });
  const request = data.request;
  return { data, text: lines(
    `Route request ${request.id} for ${request.target} expires at ${request.expiresAt}.`,
    `${request.route.cli}/${request.route.model}/${request.route.thinking} on ${request.host.name}`,
    `Apply it with studio-op routing apply ${request.id} --project ${project} (free by default; the Owner may set route-request.apply to click). Apply digest ${data.applyDigest}.`) };
}

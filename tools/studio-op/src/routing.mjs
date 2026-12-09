// AGT-4746: the routing operations an operator applies directly: card routes, prompt
// appends, review step models with undo, and the provider preference of central model
// selection. They replace the private orch-tools scripts st.js route, append-prompt.js,
// pipeline-cat.js and codex-tail.sh.
import { usage, required } from './args.mjs';
import { CLI_TYPES, COMMANDS, cardWrite, checkedText, previewRoute, readCard, readText } from './commands.mjs';
import { EXIT } from './exit-codes.mjs';
import { OperationError } from './studio.mjs';

const enc = encodeURIComponent;
const PIN_MODES = ['hard', 'preference'];
const PROVIDERS = ['claude', 'codex'];
const STEP_CHANGE = /^sr-[0-9a-f]+$/i;
const PREFERENCE_PATH = '/api/model-selection/policy/provider-preference';
// Studio unreachable or the credential refused: the remaining cards would fail the same way.
const FATAL = new Set([EXIT.UNREACHABLE, EXIT.UNAUTHENTICATED]);

function lines(...parts) {
  return parts.flat().filter(part => part !== null && part !== undefined && part !== '').join('\n');
}

function pinMode(options, fallback) {
  const pin = options.pinMode ?? fallback;
  if (!PIN_MODES.includes(pin)) throw usage('invalid-option', `--pin-mode must be ${PIN_MODES.join(' or ')}.`);
  return pin;
}

function cliType(value) {
  if (!CLI_TYPES.includes(value)) throw usage('invalid-option', `CLI must be ${CLI_TYPES.join(', ')}.`);
  return value;
}

const routeText = route => route
  ? `${route.cliType ?? '?'}/${route.model || 'default'}/${route.thinkingLevel || 'default'} (${route.pinMode ?? 'preference'})` : '?';

/** A refusal of one card in a bulk command; anything that would fail every card is rethrown. */
function refusal(key, project, error) {
  if (!(error instanceof OperationError) || FATAL.has(error.exitCode)) throw error;
  return { key, project: project ?? null, error: error.code, exitCode: error.exitCode,
    message: error.body?.message ?? error.message };
}

/**
 * Appends one `did` entry to the operator log of each project. A failed entry
 * never undoes the change; it is reported so the operator can append it.
 */
async function logDid(ctx, projects, cardKeys, text) {
  const entries = [];
  const errors = [];
  for (const project of [...new Set(projects.filter(Boolean))]) {
    try {
      entries.push(await ctx.client.request('POST', '/api/operator/log', { body: {
        project, kind: 'did', cardKeys: cardKeys.filter(item => item.project === project).map(item => item.key),
        auditIds: [], text: checkedText(text(project), 'reason') } }));
    } catch (error) {
      if (!(error instanceof OperationError)) throw error;
      errors.push({ project, error: error.code });
      ctx.output.note(`The change is applied, but the operator log entry in ${project} failed (${error.code}). Append it with studio-op log append.`);
    }
  }
  return { logEntries: entries, logErrors: errors };
}

const reasonSuffix = options => options.reason ? ` Reason: ${checkedText(options.reason, 'reason')}` : '';

/** A bulk result: done when nothing was refused, else the first refusal's exit code. */
function bulk(data, text, refused) {
  return { data, text, ok: refused.length === 0, exitCode: refused.length === 0 ? EXIT.OK : refused[0].exitCode ?? EXIT.FAILURE };
}

async function routeCards(ctx, args, options) {
  const [cli, model, thinking, ...keys] = args;
  if (!cli || !model || !thinking || keys.length === 0 || keys.some(key => !key))
    throw usage('missing-argument', 'route CLI MODEL LEVEL KEY... [--project PROJECT] [--pin-mode hard|preference] [--dry-run]');
  cliType(cli);
  const pin = pinMode(options, 'hard');
  if (options.host) {
    // The scoped route request: a preview for one card on one runner that routing apply redeems.
    if (!options.dryRun || keys.length !== 1 || !options.project)
      throw usage('invalid-option', '--host previews one scoped route request: route CLI MODEL LEVEL KEY --dry-run --host HOST --project PROJECT.');
    try {
      return await previewRoute(ctx, options.project, { kind: 'card', target: keys[0], cli, model, thinking, pin, host: options.host });
    } catch (error) {
      // The preview needs a host that reports this CLI and model as ready; it is not the plain route edit.
      if (error instanceof OperationError && error.code === 'host-route-unsupported')
        error.message += `. route --host previews an Owner-confirmed route on host ${options.host}, which must report ${cli}/${model} as ready for coding in ${options.project}. To change the route of a card that is not running, run studio-op route ${cli} ${model} ${thinking} ${keys[0]} --project "${options.project}" or studio-op reroute ${cli} ${model} ${thinking} ${keys[0]} --project "${options.project}".`;
      throw error;
    }
  }
  const to = { cliType: cli, model, thinkingLevel: thinking, pinMode: pin };
  const results = [];
  for (const key of keys) {
    let card;
    try { card = await readCard(ctx, key, options.project); }
    catch (error) { results.push(refusal(key, options.project, error)); continue; }
    const project = options.project ?? card.projectName;
    const from = { cliType: card.cliType ?? null, model: card.model ?? null, thinkingLevel: card.thinkingLevel ?? null,
      pinMode: card.pinMode ?? null };
    if (options.dryRun) {
      // Studio refuses a running card; a card in Progress is the visible sign of a run.
      results.push({ key, project, lane: card.state, from, to, wouldRoute: card.state !== '3-progress' });
      continue;
    }
    try {
      const answer = await cardWrite(ctx, key, project, 'PUT', '/route', to);
      results.push({ key, project, routed: true, from: answer?.from ?? from, to: answer?.to ?? to });
    } catch (error) { results.push(refusal(key, project, error)); }
  }
  if (options.dryRun)
    return { data: { dryRun: true, results }, text: lines(results.map(item => item.error
      ? `${item.key}: ${item.error}: ${item.message}`
      : `${item.key}: ${routeText(item.from)} -> ${routeText(item.to)}${item.wouldRoute ? '' : ' (running: would be refused)'}`),
    'Dry run: nothing changed.') };
  const routed = results.filter(item => item.routed);
  const refused = results.filter(item => !item.routed);
  const log = routed.length === 0 ? { logEntries: [], logErrors: [] } : await logDid(ctx, routed.map(item => item.project), routed,
    project => `Routed ${routed.filter(item => item.project === project).map(item => `${item.key} ${routeText(item.from)} -> ${routeText(item.to)}`).join('; ')}.${reasonSuffix(options)}`);
  return bulk({ results, ...log }, lines(results.map(item => item.routed
    ? `${item.key}: ${routeText(item.from)} -> ${routeText(item.to)}`
    : `${item.key}: ${item.error}: ${item.message}`),
  `Routed ${routed.length} of ${results.length} cards${refused.length ? `; ${refused.length} not routed` : ''}.`), refused);
}

async function appendPrompt(ctx, keys, options) {
  if (keys.length === 0 || keys.some(key => !key))
    throw usage('missing-argument', 'prompt append KEY... --file SECTION.md [--project PROJECT]');
  const section = readText(required(options, 'file'), 'file');
  if (!section.trim()) throw usage('empty-section', 'The section file is empty.');
  const results = [];
  for (const key of keys) {
    try {
      const answer = await cardWrite(ctx, key, options.project, 'POST', '/prompt/append', { section });
      results.push({ key, appended: answer?.appended === true, skipped: answer?.appended === false, marker: answer?.marker ?? null });
    } catch (error) { results.push(refusal(key, options.project, error)); }
  }
  const refused = results.filter(item => item.error);
  const appended = results.filter(item => item.appended).length;
  return bulk({ results }, lines(results.map(item => item.error ? `${item.key}: ${item.error}: ${item.message}`
    : item.appended ? `${item.key}: appended` : `${item.key}: skipped, the prompt already holds "${item.marker}"`),
  `Appended to ${appended} of ${results.length} cards${refused.length ? `; ${refused.length} refused` : ''}.`), refused);
}

/** `--step a --step b,c` and the like; each value may list several ids. */
const listOf = values => (values ?? []).flatMap(value => value.split(',')).map(value => value.trim()).filter(Boolean);

async function setSteps(ctx, positionals, options) {
  if (positionals.length) throw usage('unexpected-argument', 'routing set-step takes options only.');
  const project = required(options, 'project');
  const steps = listOf(options.step);
  if ((steps.length > 0) === Boolean(options.match))
    throw usage('missing-option', 'Name the steps with --step ID (repeatable) or with --match REGEX, not both.');
  const pipelineTypes = listOf([...(options.pipelineType ?? []), ...(options.category ?? [])]);
  const body = {
    pipelineTypes: pipelineTypes.length ? pipelineTypes : ['task'],
    steps: steps.length ? steps : null, pattern: options.match ?? null,
    cliType: cliType(required(options, 'cli')), model: required(options, 'model'), thinkingLevel: required(options, 'thinking'),
    pinMode: pinMode(options, 'preference'), dryRun: Boolean(options.dryRun),
    reason: options.reason ? checkedText(options.reason, 'reason') : null,
  };
  const answer = await ctx.client.request('POST', `/api/projects/${enc(project)}/step-routes`, { body });
  const stepLines = (answer.steps ?? []).map(step => `${step.pipelineType} ${step.stepId}: ${routeText(step.before)} -> ${routeText(step.after)}`);
  const warnings = (answer.modelAcceptanceWarnings ?? []).map(warning => `Warning: ${warning}`);
  if (body.dryRun) return { data: answer, text: lines(stepLines, warnings, 'Dry run: nothing changed.') };
  const route = `${body.cliType}/${body.model}/${body.thinkingLevel} (${body.pinMode})`;
  const log = await logDid(ctx, [project], [], () =>
    `Set review step model ${route} in ${project} for ${body.pipelineTypes.join(', ')}: `
    + `${(answer.steps ?? []).map(step => `${step.pipelineType}:${step.stepId} was ${routeText(step.before)}`).join('; ')}. `
    + `Step route change ${answer.id}; undo with studio-op routing undo ${answer.id} --project ${project}.${reasonSuffix(options)}`);
  return { data: { ...answer, ...log }, text: lines(stepLines, warnings,
    `Step route change ${answer.id} applied to ${(answer.steps ?? []).length} steps. Undo: studio-op routing undo ${answer.id} --project ${project}`) };
}

async function undoSteps(ctx, id, options) {
  const project = required(options, 'project');
  const answer = await ctx.client.request('POST', `/api/projects/${enc(project)}/step-routes/${enc(id)}/undo`);
  const log = answer.replay ? { logEntries: [], logErrors: [] } : await logDid(ctx, [project], [], () =>
    `Undid step route change ${id} in ${project}: restored ${(answer.steps ?? []).map(step => `${step.pipelineType}:${step.stepId} ${routeText(step.restored)}`).join('; ')}.${reasonSuffix(options)}`);
  return { data: { ...answer, ...log }, text: lines(
    (answer.steps ?? []).map(step => `${step.pipelineType} ${step.stepId}: restored ${routeText(step.restored)}`),
    `Step route change ${id} ${answer.replay ? 'was already undone' : 'undone'}.`) };
}

async function stepChanges(ctx, positionals, options) {
  if (positionals.length) throw usage('unexpected-argument', 'routing changes --project PROJECT');
  const project = required(options, 'project');
  const answer = await ctx.client.request('GET', `/api/projects/${enc(project)}/step-routes`);
  const changes = answer.changes ?? [];
  return { data: answer, text: lines(changes.length === 0 ? `No step route changes in ${project}.` : null,
    changes.map(change => `${change.id} ${change.at} ${change.actor} ${change.route?.cli}/${change.route?.model}/${change.route?.thinking} (${change.route?.pin}) `
      + `${(change.steps ?? []).map(step => `${step.pipelineType}:${step.stepId}`).join(', ')}${change.undoneAt ? ` undone ${change.undoneAt}` : ''}`)) };
}

/** `--until 2026-12-08T12:00Z` and `--until 80%`; both may be given, the first one reached ends it. */
function untilOf(values) {
  let until = null;
  let untilUsedPercent = null;
  for (const value of values ?? []) {
    const percent = /^(\d{1,3})%$/.exec(value.trim());
    if (percent) {
      untilUsedPercent = Number(percent[1]);
      if (untilUsedPercent < 1 || untilUsedPercent > 100) throw usage('invalid-option', '--until N% takes 1 to 100 percent.');
      continue;
    }
    // A time without a zone would be read as local time; the preference is a UTC moment.
    if (!/(?:[zZ]|[+-]\d\d:?\d\d)$/.test(value.trim()) || Number.isNaN(Date.parse(value)))
      throw usage('invalid-option', `--until takes a time with its zone, such as 2026-12-08T12:00Z, or a quota percent such as 80%; got ${value}.`);
    until = new Date(Date.parse(value)).toISOString();
  }
  return { until, untilUsedPercent };
}

function keepOf(options) {
  const keys = listOf(options.keep);
  if (options.keepFile) {
    // One key per line or separated by commas and spaces; # starts a comment.
    const text = readText(options.keepFile, 'keep-file');
    keys.push(...text.split(/\r?\n/).map(line => line.replace(/#.*/, '')).flatMap(line => line.split(/[\s,]+/)).filter(Boolean));
  }
  return [...new Set(keys)];
}

function preferenceText(state) {
  const preference = state?.preference;
  if (!preference) return 'No provider preference is set.';
  const ends = [preference.until && `until ${preference.until}`, preference.untilUsedPercent && `until ${preference.provider} quota reaches ${preference.untilUsedPercent}%`]
    .filter(Boolean).join(' or ');
  return lines(`Prefer ${preference.provider} for new and waiting cards ${ends}: ${state.active ? 'active' : `ended (${state.endReason})`}.`,
    state.usedPercent === null || state.usedPercent === undefined ? null : `${preference.provider} quota used: ${state.usedPercent}%`,
    `Keep: ${(preference.keep ?? []).join(', ') || 'none'}`,
    `Set by ${preference.setBy ?? '?'} at ${preference.setAt ?? '?'}.`);
}

/** Projects to log a workspace-wide change in: the named one, else every readable one. */
async function logProjects(ctx, options) {
  if (options.project) return [options.project];
  const paths = await ctx.client.request('GET', '/api/watch-paths');
  return (Array.isArray(paths) ? paths : []).map(entry => entry.name).filter(Boolean);
}

async function prefer(ctx, positionals, options) {
  const [provider, ...rest] = positionals;
  if (rest.length) throw usage('unexpected-argument', 'routing prefer PROVIDER --until TIME|N% [--keep KEY]... | routing prefer --off');
  if (options.off) {
    if (provider || options.until || options.keep || options.keepFile)
      throw usage('invalid-option', 'routing prefer --off takes no provider, --until or --keep.');
    const answer = await ctx.client.request('DELETE', PREFERENCE_PATH);
    const log = !answer.ended ? { logEntries: [], logErrors: [] } : await logDid(ctx, await logProjects(ctx, options), [],
      () => `Ended the provider preference for ${answer.previous?.provider}.${reasonSuffix(options)}`);
    return { data: { ...answer, ...log }, text: answer.ended ? `Provider preference for ${answer.previous?.provider} ended.` : 'No provider preference was set.' };
  }
  if (!provider) {
    if (options.until || options.keep || options.keepFile) throw usage('missing-argument', 'Name the provider: routing prefer claude --until TIME.');
    const state = await ctx.client.request('GET', PREFERENCE_PATH);
    return { data: state, text: preferenceText(state) };
  }
  if (!PROVIDERS.includes(provider)) throw usage('invalid-option', `The provider is ${PROVIDERS.join(' or ')}.`);
  const { until, untilUsedPercent } = untilOf(options.until);
  if (until === null && untilUsedPercent === null)
    throw usage('missing-option', 'Name when the preference ends: --until 2026-12-08T12:00Z, --until 80% or both.');
  const keep = keepOf(options);
  const answer = await ctx.client.request('PUT', PREFERENCE_PATH, { body: { provider, until, untilUsedPercent, keep } });
  const log = await logDid(ctx, await logProjects(ctx, options), [], () =>
    `Prefer ${provider} for new and waiting cards${until ? ` until ${until}` : ''}${untilUsedPercent ? ` or ${untilUsedPercent}% ${provider} quota` : ''}; `
    + `keep ${keep.length ? keep.join(', ') : 'none'}.${reasonSuffix(options)}`);
  return { data: { ...answer, ...log }, text: preferenceText(answer.state) };
}

export const routingCommands = {
  route: {
    summary: 'route CLI MODEL LEVEL KEY...: pin the route of cards that are not running (--dry-run previews).',
    spec: { project: 'string', pinMode: 'string', dryRun: 'boolean', host: 'string', reason: 'string' },
    taskProtocol: true,
    run: routeCards,
  },
  'prompt append': {
    summary: 'prompt append KEY... --file SECTION.md: append a section to the prompt of cards that are not running.',
    spec: { project: 'string', file: 'string' },
    taskProtocol: true,
    run: appendPrompt,
  },
  'routing set-step': {
    summary: 'Set the model of review steps per project and category (--step or --match); routing undo restores it.',
    spec: { project: 'string', pipelineType: 'list', category: 'list', step: 'list', match: 'string', cli: 'string',
      model: 'string', thinking: 'string', pinMode: 'string', dryRun: 'boolean', reason: 'string' },
    run: setSteps,
  },
  'routing changes': {
    summary: 'The recent review step route changes of a project, newest first, with their undo ids.',
    spec: { project: 'string' },
    run: stepChanges,
  },
  'routing undo': {
    ...COMMANDS['routing undo'],
    summary: 'Undo a step route change (sr-...) or a scoped route request; --approval redeems an Owner approval.',
    spec: { ...COMMANDS['routing undo'].spec, reason: 'string' },
    run(ctx, positionals, options) {
      const [id, ...rest] = positionals;
      if (id && !rest.length && STEP_CHANGE.test(id)) {
        if (options.approval || options.attempt) throw usage('invalid-option', 'A step route change undo takes no --approval or --attempt.');
        return undoSteps(ctx, id, options);
      }
      if (options.reason) throw usage('invalid-option', '--reason applies to a step route change (sr-...).');
      return COMMANDS['routing undo'].run(ctx, positionals, options);
    },
  },
  'routing prefer': {
    summary: 'Prefer one provider for new and waiting cards until a time or quota percent, with a keep list; --off ends it.',
    spec: { until: 'list', keep: 'list', keepFile: 'string', off: 'boolean', project: 'string', reason: 'string' },
    run: prefer,
  },
};

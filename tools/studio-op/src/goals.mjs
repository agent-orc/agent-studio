// AGT-4768: goal objects (Owner decision 07.12.2026, concept "Dokumente und Ziele").
// One file per goal in the Studio data repository (AGT-4983); Studio commits every write there.
// Every write to an existing goal reads it first and sends its revision as expectedRevision.
import { positiveInteger, usage } from './args.mjs';
import { checkedText } from './commands.mjs';
import { EXIT } from './exit-codes.mjs';
import { OperationError } from './studio.mjs';

const enc = encodeURIComponent;
const TYPES = ['outcome', 'guardrail'];
const STATES = ['proposed', 'active', 'achieved', 'closed', 'dropped', 'defined', 'healthy', 'at-risk', 'breached'];
const REASON = { min: 1, max: 500 };
// AGT-5285: a goal journal entry is 1 to 4000 characters with up to 20 refs; Studio sets time and author.
const JOURNAL = { maxText: 4000, maxRefs: 20 };
const DATE = /^\d{4}-\d{2}-\d{2}$/;
const GOAL_KEY = /^([A-Za-z0-9]+)-G\d+$/i;
const DOSSIER_KEY = /^([A-Za-z0-9]+)-W\d+$/i;

function lines(...parts) {
  return parts.flat().filter(part => part !== null && part !== undefined && part !== '').join('\n');
}

function one(positionals, usageLine) {
  const [first, ...rest] = positionals;
  if (!first || rest.length) throw usage('missing-argument', usageLine);
  return first;
}

/** One line of text Studio stores in the goal file; never a token-shaped value. */
function field(value, flag) {
  const text = checkedText(String(value), flag).trim();
  if (!text || /[\r\n]/.test(text)) throw usage('invalid-option', `--${flag} is one nonempty line.`);
  return text;
}

function teamMember(value, flag) {
  const text = field(value, flag);
  if (/\s/.test(text)) throw usage('invalid-option', `--${flag} is a team member id such as security-officer.`);
  return text;
}

function date(value, flag) {
  const text = field(value, flag);
  if (!DATE.test(text) || Number.isNaN(Date.parse(`${text}T00:00:00Z`))) throw usage('invalid-option', `--${flag} is a date written yyyy-MM-dd.`);
  return text;
}

function reasonOf(options, needed) {
  if (options.reason === undefined) {
    if (needed) throw usage('reason-required', `${needed} needs --reason with one line of ${REASON.min} to ${REASON.max} characters; Studio records it in the goal history.`);
    return undefined;
  }
  const text = checkedText(String(options.reason), 'reason').trim();
  if (text.length < REASON.min || text.length > REASON.max || /[\r\n]/.test(text))
    throw usage('reason-invalid', `The reason is one line of ${REASON.min} to ${REASON.max} characters.`);
  return text;
}

function actorOf(options) {
  return options.actor === undefined ? 'Operator' : field(options.actor, 'actor');
}

/** The project: --project, else the short code before -G (or -W) in the key. */
function projectOf(options, key, shape = GOAL_KEY) {
  if (options.project !== undefined) return field(options.project, 'project');
  const match = String(key).match(shape);
  if (!match) throw usage('missing-option', `--project is required when ${key} carries no project short code.`);
  return match[1].toUpperCase();
}

function choice(value, allowed, flag) {
  const text = String(value).trim().toLowerCase();
  if (!allowed.includes(text)) throw usage('invalid-option', `--${flag} is one of ${allowed.join(', ')}.`);
  return text;
}

function contributorsOf(options) {
  if (options.clearContributors && options.contributor) throw usage('invalid-option', 'Give --contributor or --clear-contributors, not both.');
  if (options.clearContributors) return [];
  return options.contributor?.map(value => teamMember(value, 'contributor'));
}

function rankOf(value) {
  return positiveInteger(value, 'rank', { max: 999 });
}

const goalsPath = project => `/api/projects/${enc(project)}/goals`;
const goalPath = (project, key, rest = '') => `${goalsPath(project)}/${enc(key)}${rest}`;

/** Sends a goal write; an answer with success false is a refusal like an HTTP error. */
async function write(ctx, method, path, body) {
  const answer = await ctx.client.request(method, path, { body });
  if (answer?.success === false) {
    const code = answer.errorCode ?? 'goal-refused';
    throw new OperationError(code, `${method} ${path} refused ${code}${answer.error ? `: ${answer.error}` : ''}`, {
      exitCode: code === 'validation' ? EXIT.USAGE : code === 'not-found' ? EXIT.NOT_FOUND : EXIT.CONFLICT, body: answer });
  }
  return answer;
}

const readGoal = (ctx, project, key) => ctx.client.request('GET', goalPath(project, key));

/** Drops undefined values, so a PUT names only the fields that change. */
const defined = value => Object.fromEntries(Object.entries(value).filter(([, item]) => item !== undefined));

// --- text -----------------------------------------------------------------

function goalLine(goal) {
  const detail = goal.type === 'guardrail'
    ? `rank=${goal.rank ?? '-'}${goal.hardLimit ? ' hard-limit' : ''}`
    : `health=${goal.health ?? '-'}`;
  return `${goal.key} ${goal.type} ${goal.state} ${detail} owner=${goal.owner} ${goal.title}`;
}

function historyLine(entry) {
  const change = `${entry.from ?? '-'} -> ${entry.to}`;
  return `  ${entry.at} ${entry.actor} ${entry.field ? `${entry.field} ${change}` : change}: ${entry.reason}`;
}

function goalText(goal) {
  const guardrail = goal.type === 'guardrail';
  return lines(
    `${goal.key} ${goal.type} ${goal.state}: ${goal.title}`,
    `owner: ${goal.owner}`,
    `contributors: ${goal.contributors?.length ? goal.contributors.join(', ') : '-'}`,
    guardrail ? [
      `rank: ${goal.rank ?? '-'}${goal.hardLimit ? ' (hard limit)' : ''}`,
      `check: ${goal.check?.what ?? '-'} (${goal.check?.frequency ?? '-'})`,
      `threshold: ${goal.threshold?.value ?? '-'} (${goal.threshold?.status ?? '-'})`,
      `consequence: ${goal.consequence ?? '-'}`,
      `review date: ${goal.reviewDate ?? '-'}`,
      goal.continuesOutcome ? `continues outcome: ${goal.continuesOutcome}` : null,
    ] : [
      `measure: ${goal.measure ?? '-'}`,
      `target date: ${goal.targetDate ?? '-'}`,
      `health: ${goal.health ?? '-'}`,
      goal.heldAs ? `held as: ${goal.heldAs}` : null,
    ],
    `path: ${goal.path} revision: ${goal.revision}`,
    'history:', goal.history?.length ? goal.history.map(historyLine) : '  (none)',
    'documents:', goal.documents?.length
      ? goal.documents.map(doc => `  ${doc.key ?? doc.id} ${doc.title} (${doc.status}) ${doc.entryPath}`) : '  (none)');
}

// --- options --------------------------------------------------------------

const OUTCOME_FLAGS = { measure: 'measure', targetDate: 'target-date' };
const GUARDRAIL_FLAGS = { check: 'check', frequency: 'frequency', threshold: 'threshold', consequence: 'consequence',
  rank: 'rank', hardLimit: 'hard-limit', reviewDate: 'review-date' };

function refuseFlags(options, flags, type) {
  const given = Object.entries(flags).filter(([name]) => options[name] !== undefined).map(([, flag]) => `--${flag}`);
  if (given.length) throw usage('invalid-option', `${given.join(', ')} ${given.length === 1 ? 'does' : 'do'} not apply to an ${type}.`);
}

function needed(options, name, flag) {
  if (options[name] === undefined) throw usage('missing-option', `--${flag} is required.`);
  return field(options[name], flag);
}

/** The Guardrail definition shared by goal new and goal continue. */
function guardrailBody(options) {
  return { checkWhat: needed(options, 'check', 'check'), checkFrequency: needed(options, 'frequency', 'frequency'),
    threshold: needed(options, 'threshold', 'threshold'), consequence: needed(options, 'consequence', 'consequence'),
    rank: rankOf(needed(options, 'rank', 'rank')), hardLimit: options.hardLimit === true || undefined,
    reviewDate: options.reviewDate === undefined ? undefined : date(options.reviewDate, 'review-date') };
}

const GUARDRAIL_SPEC = { check: 'string', frequency: 'string', threshold: 'string', consequence: 'string', rank: 'string',
  hardLimit: 'boolean', reviewDate: 'string' };

function milestoneCommand(action, spec, count, bodyFor) {
  return {
    summary: `goal milestone ${action} KEY${count > 1 ? ' MILESTONE' : ''}${count > 2 ? ' CRITERION' : ''}: maintain an Outcome milestone.`,
    spec: { project: 'string', ...spec },
    async run(ctx, positionals, options) {
      if (positionals.length !== count) throw usage('missing-argument', this.summary);
      const [key, id, cid] = positionals;
      const body = bodyFor(options);
      const project = projectOf(options, key);
      const before = await readGoal(ctx, project, key);
      const suffix = action === 'add' ? '' : `/${enc(id)}${action === 'edit' ? '' : action === 'check' ? `/criteria/${enc(cid)}` : `/${action}`}`;
      const { goal } = await write(ctx, action === 'edit' ? 'PUT' : 'POST',
        goalPath(project, before.key ?? key, `/milestones${suffix}`), { ...body, expectedRevision: before.revision });
      return { data: { goal }, text: `Updated milestones of ${goal.key}. Revision ${goal.revision}.` };
    },
  };
}

function criterionEdits(options) {
  if (!options.criterion) return undefined;
  return Object.fromEntries(options.criterion.map(value => {
    const match = /^(C[1-9][0-9]*)=(.+)$/.exec(value);
    if (!match) throw usage('invalid-option', '--criterion must be Cn=TEXT for edits.');
    return [match[1], field(match[2], 'criterion')];
  }));
}

export const goalCommands = {
  'goal milestone add': milestoneCommand('add', { title: 'string', due: 'string', criterion: 'list' }, 1,
    options => ({ title: needed(options, 'title', 'title'), due: date(needed(options, 'due', 'due'), 'due'),
      criteria: (options.criterion ?? []).map(value => field(value, 'criterion')) })),
  'goal milestone edit': milestoneCommand('edit', { title: 'string', due: 'string', criterion: 'list' }, 2,
    options => defined({ title: options.title === undefined ? undefined : field(options.title, 'title'),
      due: options.due === undefined ? undefined : date(options.due, 'due'), criteria: criterionEdits(options) })),
  'goal milestone check': milestoneCommand('check', { done: 'string', evidenceRef: 'string' }, 3,
    options => defined({ done: choice(needed(options, 'done', 'done'), ['true', 'false'], 'done') === 'true',
      evidenceRef: options.evidenceRef === undefined ? undefined : field(options.evidenceRef, 'evidence-ref') })),
  'goal milestone move': milestoneCommand('move', { toDue: 'string', reason: 'string' }, 2,
    options => ({ toDue: date(needed(options, 'toDue', 'to-due'), 'to-due'), reason: reasonOf(options, 'goal milestone move') })),
  'goal milestone reach': milestoneCommand('reach', {}, 2, () => ({})),
  'goal milestone miss': milestoneCommand('miss', { reason: 'string' }, 2,
    options => ({ reason: reasonOf(options, 'goal milestone miss') })),

  'goal journal add': {
    summary: 'goal journal add KEY --text TEXT [--ref REF ...] [--project P]: write an operator entry in the goal journal.',
    spec: { project: 'string', text: 'string', ref: 'list' },
    async run(ctx, positionals, options) {
      const key = one(positionals, 'goal journal add KEY --text TEXT [--ref REF ...] [--project NAME]');
      if (options.text === undefined) throw usage('missing-option', '--text is required.');
      const text = checkedText(String(options.text), 'text').trim();
      if (!text || text.length > JOURNAL.maxText) throw usage('invalid-option', `--text is 1 to ${JOURNAL.maxText} characters.`);
      const refs = (options.ref ?? []).map(value => field(value, 'ref'));
      if (refs.length > JOURNAL.maxRefs) throw usage('invalid-option', `Give at most ${JOURNAL.maxRefs} --ref values.`);
      const project = projectOf(options, key);
      const answer = await ctx.client.request('POST', goalPath(project, key, '/journal'),
        { body: { kind: 'operator', text, refs } });
      const entry = answer?.entry ?? null;
      const activityLogged = answer?.activityLogged !== false;
      return { data: { entry, activityLogged },
        text: `Added ${entry?.id ?? 'an entry'} to the journal of ${key} at ${entry?.at ?? '-'}.`
          + (activityLogged ? '' : ' The entry is stored; its copy in the operator log failed.') };
    },
  },

  'goal list': {
    summary: 'goal list --project P [--type outcome|guardrail]: Guardrails by rank, then Outcomes, with state and owner.',
    spec: { project: 'string', type: 'string' },
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'goal list --project NAME [--type outcome|guardrail]');
      if (options.project === undefined) throw usage('missing-option', '--project is required.');
      const project = field(options.project, 'project');
      const type = options.type === undefined ? null : choice(options.type, TYPES, 'type');
      const answer = await ctx.client.request('GET', goalsPath(project));
      const goals = (answer?.items ?? []).filter(goal => !type || goal.type === type);
      const invalid = answer?.invalid ?? [];
      return { data: { project: answer?.projectName ?? project, count: goals.length, goals, invalid },
        text: lines(goals.length ? goals.map(goalLine) : `No ${type ? `${type}s` : 'goals'} in ${answer?.projectName ?? project}.`,
          invalid.map(item => `invalid ${item.path}: ${item.error}`)) };
    },
  },

  'goal show': {
    summary: 'goal show KEY [--project P]: fields, history and the Dossiers that serve the goal.',
    spec: { project: 'string' },
    async run(ctx, positionals, options) {
      const key = one(positionals, 'goal show KEY [--project NAME]');
      const goal = await readGoal(ctx, projectOf(options, key), key);
      return { data: { goal }, text: goalText(goal) };
    },
  },

  'goal new': {
    summary: 'goal new --project P --type outcome|guardrail --title T --owner TEAM_MEMBER: create a goal (an Outcome starts proposed, a Guardrail defined).',
    spec: { project: 'string', type: 'string', title: 'string', owner: 'string', contributor: 'list', measure: 'string',
      targetDate: 'string', ...GUARDRAIL_SPEC, reason: 'string', actor: 'string' },
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'goal new --project NAME --type outcome|guardrail --title TEXT --owner TEAM_MEMBER ...');
      if (options.project === undefined) throw usage('missing-option', '--project is required.');
      const project = field(options.project, 'project');
      if (options.type === undefined) throw usage('missing-option', '--type is required (outcome or guardrail).');
      const type = choice(options.type, TYPES, 'type');
      if (type === 'outcome') refuseFlags(options, GUARDRAIL_FLAGS, 'Outcome');
      else refuseFlags(options, OUTCOME_FLAGS, 'Guardrail');
      const body = defined({ type, title: needed(options, 'title', 'title'), owner: teamMember(needed(options, 'owner', 'owner'), 'owner'),
        contributors: options.contributor?.map(value => teamMember(value, 'contributor')),
        ...(type === 'outcome'
          ? { measure: options.measure === undefined ? undefined : field(options.measure, 'measure'),
            targetDate: options.targetDate === undefined ? undefined : date(options.targetDate, 'target-date') }
          : guardrailBody(options)),
        actor: actorOf(options), reason: reasonOf(options, null) });
      const answer = await write(ctx, 'POST', goalsPath(project), body);
      const goal = answer.goal;
      return { data: { goal }, text: `Created ${goal.key} (${goal.type}, ${goal.state}): ${goal.title}` };
    },
  },

  'goal set': {
    summary: 'goal set KEY [--title] [--owner] [--measure] ...: change goal fields; --rank, --hard-limit and --confirm-threshold are Owner only.',
    spec: { project: 'string', title: 'string', owner: 'string', contributor: 'list', clearContributors: 'boolean', measure: 'string',
      targetDate: 'string', check: 'string', frequency: 'string', threshold: 'string', consequence: 'string',
      reviewDate: 'string', rank: 'string', hardLimit: 'boolean', noHardLimit: 'boolean', confirmThreshold: 'boolean',
      reason: 'string', actor: 'string' },
    async run(ctx, positionals, options) {
      const key = one(positionals, 'goal set KEY [--project NAME] [--title TEXT] [--owner TEAM_MEMBER] ... [--rank N --reason TEXT]');
      const project = projectOf(options, key);
      const text = (name, flag) => options[name] === undefined ? undefined : field(options[name], flag);
      const fields = defined({ title: text('title', 'title'),
        owner: options.owner === undefined ? undefined : teamMember(options.owner, 'owner'), contributors: contributorsOf(options),
        measure: text('measure', 'measure'), targetDate: options.targetDate === undefined ? undefined : date(options.targetDate, 'target-date'),
        checkWhat: text('check', 'check'), checkFrequency: text('frequency', 'frequency'), threshold: text('threshold', 'threshold'),
        consequence: text('consequence', 'consequence'),
        reviewDate: options.reviewDate === undefined ? undefined : date(options.reviewDate, 'review-date') });
      if (options.hardLimit && options.noHardLimit) throw usage('invalid-option', 'Give --hard-limit or --no-hard-limit, not both.');
      const governance = defined({ rank: options.rank === undefined ? undefined : rankOf(options.rank),
        hardLimit: options.hardLimit ? true : options.noHardLimit ? false : undefined,
        confirmThreshold: options.confirmThreshold ? true : undefined });
      const owner = Object.keys(governance).length > 0;
      if (!Object.keys(fields).length && !owner)
        throw usage('nothing-to-set', 'Name at least one field to change, for example --title or --measure.');
      if (!owner && options.reason !== undefined)
        throw usage('invalid-option', '--reason goes with --rank, --hard-limit, --no-hard-limit or --confirm-threshold only.');
      const reason = owner ? reasonOf(options, '--rank, --hard-limit, --no-hard-limit and --confirm-threshold') : undefined;
      const actor = owner ? actorOf(options) : undefined;

      let goal = await readGoal(ctx, project, key);
      if (Object.keys(fields).length)
        goal = (await write(ctx, 'PUT', goalPath(project, goal.key ?? key), { expectedRevision: goal.revision, ...fields })).goal;
      if (owner) {
        try {
          goal = (await write(ctx, 'PUT', goalPath(project, goal.key ?? key, '/governance'),
            { ...governance, reason, actor, expectedRevision: goal.revision })).goal;
        } catch (error) {
          if (!(error instanceof OperationError) || error.exitCode !== EXIT.FORBIDDEN) throw error;
          const saved = Object.keys(fields).length ? ` The other fields were saved (revision ${goal.revision}).` : '';
          throw new OperationError('owner-only', `Only the Owner changes rank, hard limit and threshold confirmation; `
            + `Studio refused PUT ${goalPath(project, goal.key ?? key, '/governance')} with 403 ${error.code}.${saved}`,
          { exitCode: EXIT.FORBIDDEN, status: error.status, body: error.body });
        }
      }
      const changed = [...Object.keys(fields), ...Object.keys(governance)];
      return { data: { goal, changed }, text: `Updated ${goal.key}: ${changed.join(', ')}. Revision ${goal.revision}.` };
    },
  },

  'goal move': {
    summary: 'goal move KEY --to STATE --reason "...": change the state of a goal; Studio records the reason in its history.',
    spec: { project: 'string', to: 'string', reason: 'string', actor: 'string' },
    async run(ctx, positionals, options) {
      const key = one(positionals, 'goal move KEY --to STATE --reason "why" [--project NAME]');
      if (options.to === undefined) throw usage('missing-option', `--to is required: ${STATES.join(', ')}.`);
      const to = choice(options.to, STATES, 'to');
      const reason = reasonOf(options, 'goal move');
      const project = projectOf(options, key);
      const before = await readGoal(ctx, project, key);
      const { goal } = await write(ctx, 'POST', goalPath(project, before.key ?? key, '/move'),
        { to, reason, actor: actorOf(options), expectedRevision: before.revision });
      return { data: { goal, from: before.state, to: goal.state }, text: `Moved ${goal.key} from ${before.state} to ${goal.state}: ${reason}` };
    },
  },

  'goal continue': {
    summary: 'goal continue KEY --check --frequency --threshold --consequence --rank N --reason "...": an achieved Outcome continues as a Guardrail.',
    spec: { project: 'string', ...GUARDRAIL_SPEC, title: 'string', reason: 'string', actor: 'string' },
    async run(ctx, positionals, options) {
      const key = one(positionals, 'goal continue KEY --check TEXT --frequency TEXT --threshold TEXT --consequence TEXT --rank N --reason "why"');
      const body = defined({ ...guardrailBody(options), title: options.title === undefined ? undefined : field(options.title, 'title'),
        reason: reasonOf(options, 'goal continue'), actor: actorOf(options) });
      const project = projectOf(options, key);
      const before = await readGoal(ctx, project, key);
      const answer = await write(ctx, 'POST', goalPath(project, before.key ?? key, '/continue-as-guardrail'),
        { ...body, expectedRevision: before.revision });
      const guardrail = answer.goal;
      const outcome = answer.outcome ?? null;
      return { data: { outcome, guardrail },
        text: `${outcome?.key ?? key} continues as Guardrail ${guardrail.key} (rank ${guardrail.rank}, ${guardrail.state}); `
          + `${outcome?.key ?? key} stays ${outcome?.state ?? 'achieved'} and is held as ${guardrail.key}.` };
    },
  },
};

/** The Dossier field flags of doc set (AGT-4761); a goal link goes in its own call. */
const DOC_FIELD_FLAGS = ['kind', 'state', 'area', 'tag', 'clearTags', 'title', 'summary', 'reason', 'revision'];
const flagName = name => name.replace(/[A-Z]/g, letter => `-${letter.toLowerCase()}`);

/** Replaces the goals a Dossier serves through PUT /api/projects/{p}/workbenches/{id}/goals. */
async function setDossierGoals(ctx, positionals, options) {
  const dossier = one(positionals, 'doc set DOSSIER [--project NAME] (--goal KEY ... | --clear-goals)');
  if (options.goal && options.clearGoals) throw usage('invalid-option', 'Give --goal or --clear-goals, not both.');
  const goals = options.clearGoals ? [] : options.goal.map(value => {
    const text = field(value, 'goal');
    if (!GOAL_KEY.test(text)) throw usage('invalid-option', `--goal ${text} is not a goal key such as AGT-G1.`);
    return text.toUpperCase();
  });
  const project = projectOf(options, dossier, DOSSIER_KEY);
  let id = dossier;
  if (DOSSIER_KEY.test(dossier)) {
    // A Dossier key (AGT-W12) names its folder through the catalogue, history included.
    const catalogue = await ctx.client.request('GET', `/api/projects/${enc(project)}/workbenches`, { query: { history: 'true' } });
    const item = (catalogue?.items ?? []).find(entry => String(entry.key ?? '').toLowerCase() === dossier.toLowerCase());
    if (!item) throw new OperationError('dossier-not-found', `No Dossier with key ${dossier} in ${project}.`, { exitCode: EXIT.NOT_FOUND });
    id = item.id;
  }
  const answer = await write(ctx, 'PUT', `/api/projects/${enc(project)}/workbenches/${enc(id)}/goals`, { goals });
  const linked = answer?.goals ?? goals;
  const name = id === dossier ? id : `${dossier} (${id})`;
  return { data: { project, dossier: id, key: DOSSIER_KEY.test(dossier) ? dossier.toUpperCase() : null, goals: linked, revision: answer?.revision ?? null },
    text: linked.length ? `Dossier ${name} serves ${linked.join(', ')}.` : `Dossier ${name} serves no goal.` };
}

/**
 * doc set with goal links: --goal or --clear-goals replaces the goals a Dossier
 * serves; without them the AGT-4761 field command runs unchanged.
 */
export function withGoalLinks(fieldCommand) {
  return {
    ...fieldCommand,
    summary: `${fieldCommand.summary} Or doc set DOSSIER [--project P] (--goal KEY ... | --clear-goals): replace the goals a Dossier serves.`,
    spec: { ...fieldCommand.spec, goal: 'list', clearGoals: 'boolean' },
    async run(ctx, positionals, options) {
      if (options.goal === undefined && !options.clearGoals) return fieldCommand.run(ctx, positionals, options);
      const fields = DOC_FIELD_FLAGS.filter(name => options[name] !== undefined && options[name] !== false);
      if (fields.length)
        throw usage('invalid-option', `Set goals in their own doc set; --${fields.map(flagName).join(', --')} need a second call.`);
      return setDossierGoals(ctx, positionals, options);
    },
  };
}

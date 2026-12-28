// AGT-4761 (Owner decision S3): Dossiers from the terminal. doc new, publish, set, move and delete (CH-8) write through
// /api/projects/{project}/dossiers; doc show and the revision reads use GET /api/projects/{project}/dossiers/{id},
// which serves the published Wiki snapshot without Git; doc list and board read /api/workbenches and the shared
// kind map at /api/dossiers/kinds. Kinds, states and columns live only in that map (backend/Policies/dossier-kinds.v1.json):
// studio-op never keeps its own copy. Contract: docs/operations/setup/studio-op.md, section "Dossiers".
import fs from 'node:fs';
import path from 'node:path';
import { required, usage } from './args.mjs';
import { checkedText } from './commands.mjs';
import { OperationError } from './studio.mjs';

const enc = encodeURIComponent;
/** Mirrors DossierPagePolicy.MaxPageBytes; Studio checks it again. */
export const MAX_PAGE_BYTES = 2 * 1024 * 1024;
const FORMATS = ['markdown', 'html'];
const REASON_MAX = 500;

/** The page format of a file: from --format, else from its extension. */
export function pageFormat(file, format) {
  if (format !== undefined) {
    if (!FORMATS.includes(format)) throw usage('invalid-option', `--format must be ${FORMATS.join(' or ')}.`);
    return format;
  }
  const extension = path.extname(file).toLowerCase();
  if (['.html', '.htm'].includes(extension)) return 'html';
  if (['.md', '.markdown'].includes(extension)) return 'markdown';
  throw usage('invalid-option', `Cannot tell the format of ${file}; name it .html or .md, or pass --format html|markdown.`);
}

/** Reads a local page: at most 2 MiB, UTF-8, no token-shaped value. */
export function readPage(file, flag) {
  let size;
  try { size = fs.statSync(file).size; }
  catch (error) { throw usage('file-unreadable', `Cannot read ${flag ? `--${flag} ` : ''}${file} (${error.code}).`); }
  if (size > MAX_PAGE_BYTES)
    throw usage('page-too-large', `${file} has ${size} bytes; a Dossier page holds at most ${MAX_PAGE_BYTES} bytes (2 MiB).`);
  return checkedText(fs.readFileSync(file, 'utf8'), flag ?? 'file');
}

function reasonOf(value) {
  const reason = value === undefined ? '' : checkedText(String(value), 'reason').trim();
  if (!reason || reason.length > REASON_MAX || /[\r\n]/.test(reason))
    throw usage('reason-required', `Give --reason with one line of 1 to ${REASON_MAX} characters; the Dossier history records it.`);
  return reason;
}

function oneId(positionals, line) {
  const [id, ...rest] = positionals;
  if (!id || rest.length) throw usage('missing-argument', line);
  return id;
}

/**
 * Sends one authoring request. A refusal keeps the exit code of its HTTP
 * status (400 is 2, 404 is 5, 409 and 428 are 6) and takes the Dossier
 * route's own code and sentence, with the allowed values when it names them.
 */
async function write(ctx, method, route, body, query) {
  try { return await ctx.client.request(method, route, { body, query }); }
  catch (error) {
    if (!(error instanceof OperationError) || !error.body?.errorCode) throw error;
    const allowed = Array.isArray(error.body.allowed) && error.body.allowed.length ? ` Allowed: ${error.body.allowed.join(', ')}.` : '';
    throw new OperationError(error.body.errorCode, `${error.body.error ?? error.message}${allowed}`,
      { exitCode: error.exitCode, status: error.status, body: error.body });
  }
}

const dossierRoute = (project, id, rest = '') => `/api/projects/${enc(project)}/dossiers${id ? `/${enc(id)}` : ''}${rest}`;

/** One Dossier, its revision and with `page` its page: GET /api/projects/{project}/dossiers/{id}. */
async function readDossier(ctx, project, id, page = false) {
  return ctx.client.request('GET', dossierRoute(project, id), { query: page ? { page: 'true' } : undefined });
}

/** The current Dossier revision, read when --revision is not given. */
async function currentRevision(ctx, project, id) {
  const read = await readDossier(ctx, project, id);
  if (!read?.revision)
    throw new OperationError('revision-unavailable', `Studio returned no revision for ${id}; pass --revision.`, { exitCode: 1 });
  return read.revision;
}

async function revisionFor(ctx, project, id, options) {
  return options.revision ?? currentRevision(ctx, project, id);
}

async function decisionDocument(ctx, key, project) {
  const overview = await ctx.client.request('GET', '/api/workbenches', { query: { project } });
  const matches = (overview?.items ?? []).filter(({ workbench }) => workbench.valid !== false
    && [workbench.id, workbench.key].some(value => value?.toLowerCase() === key.toLowerCase()));
  if (matches.length !== 1)
    throw new OperationError(matches.length ? 'ambiguous-document' : 'not-found',
      matches.length ? `Several documents match ${key}; pass --project.` : `No document matches ${key}.`,
      { exitCode: matches.length ? 2 : 5 });
  return matches[0];
}

async function changeDecision(ctx, document, change) {
  const { projectName, workbench } = document;
  if (!workbench.decisionRevision)
    throw new OperationError('not-found', `No decisions in ${workbench.key ?? workbench.id}.`, { exitCode: 5 });
  return write(ctx, 'POST', dossierRoute(projectName, workbench.id, '/decisions'),
    { ...change, expectedRevision: workbench.decisionRevision });
}

/** One line per written Dossier. */
function writtenLine(verb, result) {
  const where = result.kind ? `${result.kind} ${result.state ?? result.status}` : result.status;
  return `${verb} ${result.key ?? result.id} ${result.id} (${where}, column ${result.column ?? '-'}) at ${result.path}, revision ${result.revision}`;
}

// --- reads ------------------------------------------------------------------

/** The Dossiers as /api/workbenches lists them, one row each, with the board fields. */
export async function readDossiers(ctx, project) {
  const overview = await ctx.client.request('GET', '/api/workbenches', { query: { project } });
  return (overview?.items ?? []).map(({ projectName, workbench: item }) => ({
    project: projectName, key: item.key ?? null, id: item.id, title: item.title, valid: item.valid !== false,
    status: item.status, kind: item.kind ?? null, kindLabel: item.kindLabel ?? null, state: item.state ?? null, column: item.valid === false ? null : item.column ?? null,
    tags: item.tags ?? [], entryPath: item.entryPath, entryFormat: item.entryFormat ?? 'html', updatedAtUtc: item.updatedAtUtc,
    cardsDone: item.documentation?.terminalCount ?? 0, cardsTotal: item.documentation?.totalCount ?? 0,
    openDecisions: item.openDecisionCount ?? 0, error: item.error ?? null,
  }));
}

/**
 * The filters of doc list and doc board. Area and tags match the Dossier's
 * tag ids like the Studio list filter: every named tag must be present.
 * --status matches the develop status, the kind's state or the board column.
 */
export function filterDossiers(rows, options) {
  const same = (left, right) => String(left ?? '').toLowerCase() === String(right ?? '').toLowerCase();
  const wanted = [...(options.area ? [options.area] : []), ...(options.tag ?? [])];
  return rows.filter(row => (!options.kind || same(row.kind, options.kind))
    && (!options.status || [row.status, row.state, row.column].some(value => same(value, options.status)))
    && wanted.every(tag => row.tags.some(id => same(id, tag))));
}

function listLine(row) {
  const where = row.kind ? `${row.kindLabel ?? row.kind}/${row.state ?? row.status}` : row.status;
  return `${(row.key ?? row.id).padEnd(10)} ${where.padEnd(24)} ${row.title}${row.tags.length ? `  [${row.tags.join(', ')}]` : ''}`
    + `${row.valid ? '' : `  needs attention: ${row.error ?? 'invalid descriptor'}`}`;
}

/** Groups rows by board column in map order; invalid descriptors close the board as "Needs attention". */
export function boardOf(rows, columns) {
  const groups = columns.map(column => ({ id: column.id, label: column.label, items: rows.filter(row => row.column === column.id) }));
  const rest = rows.filter(row => !columns.some(column => column.id === row.column));
  if (rest.length) groups.push({ id: 'needs-attention', label: 'Needs attention', items: rest });
  return groups.map(group => ({
    ...group, count: group.items.length,
    cardsDone: group.items.reduce((sum, row) => sum + row.cardsDone, 0),
    cardsTotal: group.items.reduce((sum, row) => sum + row.cardsTotal, 0),
    openDecisions: group.items.reduce((sum, row) => sum + row.openDecisions, 0),
  }));
}

function boardText(groups) {
  return groups.flatMap(group => [
    `${group.label} (${group.count}): cards ${group.cardsDone}/${group.cardsTotal} done, ${group.openDecisions} open decision${group.openDecisions === 1 ? '' : 's'}`,
    ...group.items.map(row => `  ${(row.key ?? row.id).padEnd(10)} ${(row.kindLabel ?? row.kind ?? '-').padEnd(9)} ${row.title}`
      + `  cards ${row.cardsDone}/${row.cardsTotal}${row.openDecisions ? `, ${row.openDecisions} open` : ''}`),
    ...(group.items.length ? [] : ['  -']),
  ]).join('\n');
}

const FILTERS = { project: 'string', kind: 'string', area: 'string', tag: 'list', status: 'string' };

export const docCommands = {
  'doc new': {
    summary: 'doc new --project P --title T: create a draft Dossier (Markdown) and print its key, id, path and revision.',
    spec: { project: 'string', title: 'string', summary: 'string', kind: 'string', area: 'string', tag: 'list',
      bodyFile: 'string', format: 'string', slug: 'string' },
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'doc new takes options only; the page comes from --body-file.');
      const project = required(options, 'project');
      const title = checkedText(required(options, 'title'), 'title');
      const format = options.bodyFile ? pageFormat(options.bodyFile, options.format) : pageFormat('', options.format ?? 'markdown');
      const body = options.bodyFile ? readPage(options.bodyFile, 'body-file') : undefined;
      const result = await write(ctx, 'POST', dossierRoute(project), {
        title, summary: options.summary === undefined ? undefined : checkedText(options.summary, 'summary'),
        kind: options.kind, area: options.area, tags: options.tag, body, format, slug: options.slug });
      return { data: { dossier: result }, text: writtenLine('Created draft', result) };
    },
  },

  'doc publish': {
    summary: 'doc publish FILE --project P (--new --title T | --id ID): publish a local HTML or Markdown page as a Dossier.',
    spec: { project: 'string', new: 'boolean', id: 'string', title: 'string', summary: 'string', kind: 'string',
      area: 'string', tag: 'list', format: 'string', slug: 'string', revision: 'string' },
    async run(ctx, positionals, options) {
      const file = oneId(positionals, 'doc publish FILE --project P (--new --title T | --id ID [--revision R])');
      const project = required(options, 'project');
      if (Boolean(options.new) === Boolean(options.id))
        throw usage('missing-option', 'Give --new for a new Dossier or --id ID to replace the page of an existing one.');
      const format = pageFormat(file, options.format);
      const content = readPage(file);
      if (options.new) {
        const result = await write(ctx, 'POST', dossierRoute(project), {
          title: checkedText(required(options, 'title'), 'title'),
          summary: options.summary === undefined ? undefined : checkedText(options.summary, 'summary'),
          kind: options.kind, area: options.area, tags: options.tag, body: content, format, slug: options.slug });
        return { data: { dossier: result, created: true }, text: writtenLine('Published new draft', result) };
      }
      for (const flag of ['title', 'summary', 'kind', 'area', 'tag', 'slug'])
        if (options[flag] !== undefined) throw usage('unexpected-option', `--${flag} belongs to --new; change fields of ${options.id} with doc set.`);
      const expectedRevision = await revisionFor(ctx, project, options.id, options);
      const result = await write(ctx, 'PUT', dossierRoute(project, options.id, '/page'), { content, format, expectedRevision });
      return { data: { dossier: result, created: false }, text: writtenLine('Published page of', result) };
    },
  },

  'doc set': {
    summary: 'doc set ID --project P [--kind K] [--area A] [--tag T]... [--title T] [--summary S]: set Dossier fields.',
    spec: { project: 'string', kind: 'string', state: 'string', area: 'string', tag: 'list', clearTags: 'boolean',
      title: 'string', summary: 'string', reason: 'string', revision: 'string' },
    async run(ctx, positionals, options) {
      const id = oneId(positionals, 'doc set ID --project P [--kind K] [--area A] [--tag T]... [--title T] [--summary S] [--revision R]');
      const project = required(options, 'project');
      if (options.clearTags && options.tag) throw usage('invalid-option', 'Give --tag or --clear-tags, not both.');
      const body = {
        kind: options.kind, state: options.state, area: options.area,
        tags: options.clearTags ? [] : options.tag,
        title: options.title === undefined ? undefined : checkedText(options.title, 'title'),
        summary: options.summary === undefined ? undefined : checkedText(options.summary, 'summary'),
        reason: options.reason === undefined ? undefined : reasonOf(options.reason),
      };
      if (Object.entries(body).every(([key, value]) => key === 'reason' || value === undefined))
        throw usage('missing-option', 'Name at least one of --kind, --area, --tag, --clear-tags, --title or --summary.');
      body.expectedRevision = await revisionFor(ctx, project, id, options);
      const result = await write(ctx, 'PUT', dossierRoute(project, id, '/fields'), body);
      return { data: { dossier: result }, text: writtenLine('Updated', result) };
    },
  },

  'doc move': {
    summary: 'doc move ID --to STATE --reason "why" --project P: move a Dossier to a state of its kind (or a status).',
    spec: { project: 'string', to: 'string', reason: 'string', revision: 'string' },
    async run(ctx, positionals, options) {
      const id = oneId(positionals, 'doc move ID --to STATE --reason "why" --project P [--revision R]');
      const project = required(options, 'project');
      const to = required(options, 'to');
      const reason = reasonOf(options.reason);
      const expectedRevision = await revisionFor(ctx, project, id, options);
      const result = await write(ctx, 'POST', dossierRoute(project, id, '/move'), { to, reason, expectedRevision });
      return { data: { dossier: result }, text: result.changed === false
        ? `${result.key ?? id} is already ${result.state ?? result.status}; nothing changed.`
        : writtenLine('Moved', result) };
    },
  },

  'doc delete': {
    summary: 'doc delete ID --project P [--revision R]: delete a Dossier that is still a Draft (its folder, in one commit).',
    spec: { project: 'string', revision: 'string' },
    async run(ctx, positionals, options) {
      const id = oneId(positionals, 'doc delete ID --project P [--revision R]');
      const project = required(options, 'project');
      const expectedRevision = await revisionFor(ctx, project, id, options);
      const result = await write(ctx, 'DELETE', dossierRoute(project, id), undefined, { expectedRevision });
      return { data: { dossier: result }, text: `Deleted draft ${result.key ?? result.id} ${result.id} (${result.path})` };
    },
  },

  'doc decide': {
    summary: 'doc decide KEY DECISION-ID [--project P] [--option X] [--reason WHY]: record a choice.',
    spec: { project: 'string', option: 'string', reason: 'string' },
    async run(ctx, positionals, options) {
      const [key, decisionId, ...rest] = positionals;
      if (!key || !decisionId || rest.length)
        throw usage('missing-argument', 'doc decide KEY DECISION-ID [--project P] [--option X] [--reason WHY]');
      const reason = options.reason === undefined ? undefined : reasonOf(options.reason);
      const document = await decisionDocument(ctx, key, options.project);
      const result = await changeDecision(ctx, document, { action: 'decide', decisionId, option: options.option, reason });
      return { data: { dossier: result, decisionId }, text: `${key} ${decisionId} is Decided.` };
    },
  },

  'doc confirm-assumed': {
    summary: 'doc confirm-assumed KEY [--project P] [--all]: confirm the sole Assumed decision, or all Assumed decisions.',
    spec: { project: 'string', all: 'boolean' },
    async run(ctx, positionals, options) {
      const key = oneId(positionals, 'doc confirm-assumed KEY [--project P] [--all]');
      const document = await decisionDocument(ctx, key, options.project);
      const decisionIds = (document.workbench.decisionEntries ?? [])
        .filter(entry => entry.status === 'assumed').map(entry => entry.id);
      if (decisionIds.length === 0)
        return { data: { decisionIds }, text: `No Assumed decisions in ${key}.` };
      if (decisionIds.length > 1 && !options.all)
        throw usage('selection-required', `Use --all to confirm ${decisionIds.join(', ')}, or use doc decide to confirm one.`);
      const result = await changeDecision(ctx, document, { action: 'confirm-assumed', decisionIds });
      return { data: { dossier: result, decisionIds }, text: `Confirmed ${decisionIds.join(', ')} in ${key}.` };
    },
  },

  'doc list': {
    summary: 'doc list [--project P] [--kind K] [--area A] [--tag T]... [--status S]: the Dossiers with their status.',
    spec: FILTERS,
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'doc list takes options only.');
      const rows = filterDossiers(await readDossiers(ctx, options.project), options);
      return { data: { count: rows.length, dossiers: rows },
        text: rows.length ? rows.map(listLine).join('\n') : 'No Dossiers match.' };
    },
  },

  'doc show': {
    summary: 'doc show ID --project P [--page]: one Dossier with its revision, history and cards; --page prints the page.',
    spec: { project: 'string', page: 'boolean' },
    async run(ctx, positionals, options) {
      const id = oneId(positionals, 'doc show ID --project P [--page]');
      const project = required(options, 'project');
      const document = await readDossier(ctx, project, id, options.page);
      const item = document.dossier ?? {};
      const dossier = {
        key: item.key ?? null, id: item.id, title: item.title, summary: item.summary, status: item.status,
        kind: item.kind ?? null, state: item.state ?? null, column: item.column ?? null, tags: item.tags ?? [],
        path: item.entryPath, entryFormat: item.entryFormat ?? 'html', revision: document.revision ?? null,
        updatedAtUtc: item.updatedAtUtc, editedBy: item.editedBy ?? null, history: item.lifecycleHistory ?? [],
        cardsDone: item.documentation?.terminalCount ?? 0, cardsTotal: item.documentation?.totalCount ?? 0,
        openDecisions: item.openDecisionCount ?? 0, assumedDecisions: item.assumedDecisionCount ?? 0,
        decisions: item.decisionEntries ?? [],
      };
      if (options.page) return { data: { dossier, page: document.page ?? null }, text: document.page ?? '' };
      return { data: { dossier }, text: [
        `${dossier.key ?? dossier.id} ${dossier.title}`,
        `  id ${dossier.id}, ${dossier.kind ? `${dossier.kind} ${dossier.state ?? dossier.status}` : dossier.status}, column ${dossier.column ?? '-'}`,
        `  tags ${dossier.tags.length ? dossier.tags.join(', ') : '-'}`,
        `  page ${dossier.path} (${dossier.entryFormat})`,
        `  revision ${dossier.revision ?? '-'}`,
        `  cards ${dossier.cardsDone}/${dossier.cardsTotal} done, ${dossier.openDecisions} open decision${dossier.openDecisions === 1 ? '' : 's'}, ${dossier.assumedDecisions} assumed`,
        ...dossier.decisions.map(entry => `  ${entry.id} ${entry.status}: ${entry.title}`),
        `  ${dossier.summary}`,
        ...dossier.history.map(entry => `  ${entry.editedAtUtc} ${entry.state} by ${entry.editedBy ?? '-'}${entry.note ? `: ${entry.note}` : ''}`),
      ].join('\n') };
    },
  },

  'doc board': {
    summary: 'doc board [--project P] [filters]: the Dossiers by board column with counts, cards done and open decisions.',
    spec: FILTERS,
    async run(ctx, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'doc board takes options only.');
      const [map, rows] = await Promise.all([ctx.client.request('GET', '/api/dossiers/kinds'), readDossiers(ctx, options.project)]);
      const columns = boardOf(filterDossiers(rows, options), map?.columns ?? []);
      return { data: { columns }, text: boardText(columns) };
    },
  },
};

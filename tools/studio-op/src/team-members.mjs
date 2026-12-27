import { required, usage } from './args.mjs';
import { checkedText } from './commands.mjs';
import { EXIT } from './exit-codes.mjs';
import { OperationError } from './studio.mjs';

const installation = '/api/team-members/installation/instances';
const installationId = 'installation-model-watch';
const workspacePath = id => `/api/workspaces/${encodeURIComponent(id)}/team-members/instances`;
const ownerSession = { ownerSessionFile: 'string' };
const noteKinds = ['owner-preference', 'observation', 'lesson'];
const openStates = ['open', 'draft', 'deferred'];

function table(headers, rows) {
  return [headers, ...rows].map(row => row.map(value =>
    String(value ?? 'Unavailable').replace(/[\t\r\n]/g, ' ')).join('\t')).join('\n');
}

function argumentsFor(positionals, count, syntax) {
  if (positionals.length !== count) throw usage('invalid-arguments', `Use studio-op member ${syntax}.`);
}

function parseHandle(value) {
  const handle = value.toLowerCase();
  if (handle.length > 64 || !/^@[a-z0-9]+(?:-[a-z0-9]+)*$/.test(handle))
    throw usage('invalid-team-member-handle', 'Use an @handle with letters, numbers and single hyphens.');
  return handle;
}

function isAccessRefusal(error) {
  return error instanceof OperationError && [401, 403].includes(error.status);
}

function ownerGuidance(error) {
  if (error.code === 'step-up-required' || error.code === 'step-up-other-action')
    error.message += ' A confirmation admits only the exact request it was given for. Repeat member create with --code and a new second-factor code, or perform the action in Studio.';
  else if (isAccessRefusal(error) && error.code !== 'approval-required')
    error.message += ' Use an active Owner browser session with --owner-session-file, or perform the action in Studio.';
  return error;
}

/** Gives the Owner's second factor for exactly this create request; Studio admits no other one with it. */
async function confirmCreate(client, code, path, body) {
  await client.request('POST', '/api/auth/step-up', { body: {
    code, purpose: { action: 'team-member.change', method: 'POST', path, query: '', body: JSON.stringify(body) },
  } });
}

async function projectOf(client, reference) {
  const projects = await client.request('GET', '/api/projects');
  const key = reference.toLowerCase();
  const matches = projects.filter(project => [project.id, project.displayName, project.shortCode]
    .some(value => value?.toLowerCase() === key));
  const project = matches.find(project => project.id.toLowerCase() === key);
  if (project) return project;
  if (matches.length > 1) throw usage('ambiguous-project', `Several projects match "${reference}". Use the project ID.`);
  if (matches.length === 0)
    throw new OperationError('project-not-found', `Project "${reference}" was not found.`, { exitCode: EXIT.NOT_FOUND });
  return matches[0];
}

async function collections(client) {
  const workspaces = await client.request('GET', '/api/workspaces');
  return [...workspaces.map(workspace => workspacePath(workspace.id)), installation];
}

async function readCollection(client, path, query) {
  try {
    return { path, teamMembers: await client.request('GET', path, { query }) };
  } catch (error) {
    if (isAccessRefusal(error)) return { path, error };
    throw error;
  }
}

async function findTeamMember(client, handle, paths) {
  const found = await Promise.all((paths ?? await collections(client)).map(path => readCollection(client, path)));
  for (const { path, teamMembers } of found) {
    const teamMember = teamMembers?.find(teamMember => teamMember.handle === handle || teamMember.previousHandles?.includes(handle));
    if (teamMember) return { teamMember, path: `${path}/${encodeURIComponent(teamMember.instanceId)}` };
  }
  const message = `Team member ${handle} was not found in the accessible collections.`;
  const denied = found.find(result => result.error)?.error;
  if (denied) {
    denied.message += ` ${message}`;
    throw denied;
  }
  throw new OperationError('team-member-not-found', message, { exitCode: EXIT.NOT_FOUND });
}

async function count(client, path, predicate = () => true) {
  try {
    return (await client.request('GET', path)).filter(predicate).length;
  } catch (error) {
    if (isAccessRefusal(error) || (path.endsWith('/notes') && error instanceof OperationError
      && (error.code === 'team-member-notes-repository-unavailable' || error.status === 503))) return null;
    throw error;
  }
}

function identity(teamMember) {
  return [teamMember.handle, teamMember.displayName, teamMember.roleId, teamMember.descriptorRevision,
    `${teamMember.place.kind}/${teamMember.place.id}`, teamMember.state];
}

const identityHeaders = ['Handle', 'Name', 'Agent role', 'Revision', 'Place', 'State'];

function instanceResult(teamMember) {
  return { data: { teamMember }, text: table(identityHeaders, [identity(teamMember)]) };
}

function notePath({ teamMember, path }) {
  if (teamMember.place.kind !== 'project')
    throw usage('team-member-project-required', 'Project notes require a project team member.');
  return `${path}/notes`;
}

async function changeNote(client, notesPath, noteId, action, reason) {
  const notes = await client.request('GET', notesPath);
  const entry = notes.find(entry => entry.note.id === noteId);
  if (!entry) throw new OperationError('team-member-note-not-found', `Team member note ${noteId} was not found.`, { exitCode: EXIT.NOT_FOUND });
  const path = `${notesPath}/${encodeURIComponent(noteId)}`;
  if (action === 'promote') {
    const draft = await client.request('POST', `${path}/propose-rule`, { body: { revision: entry.revision } });
    return { data: { noteId, draft }, text: `Project rule draft ${draft.taskKey ?? draft.id} for ${noteId}.` };
  }
  await client.request('DELETE', path, { query: { revision: entry.revision } });
  return { data: { noteId, reason }, text: `Queued deletion of ${noteId}. Reason recorded in this invocation only.` };
}

const operations = {
  'member list': {
    summary: 'List team member instances [--project P] [--role R] [--search TEXT].',
    spec: { project: 'string', role: 'string', search: 'string' },
    async run({ client }, args, options) {
      argumentsFor(args, 0, 'list [--project P] [--role R] [--search TEXT]');
      const project = options.project === undefined ? null : await projectOf(client, required(options, 'project'));
      const role = options.role === undefined ? null : required(options, 'role');
      const paths = project ? [workspacePath(project.workspaceId)] : await collections(client);
      const query = options.search === undefined ? undefined : { q: required(options, 'search') };
      const results = await Promise.all(paths.map(path => readCollection(client, path, query)));
      const denied = results.filter(result => result.error);
      if (denied.length === results.length) throw denied[0].error;
      const teamMembers = [];
      for (const { path, teamMembers: instances = [] } of results) {
        for (const teamMember of instances) {
          if (project && (teamMember.place.kind !== 'project' || teamMember.place.id !== project.id)) continue;
          if (role && teamMember.roleId !== role) continue;
          const instance = `${path}/${encodeURIComponent(teamMember.instanceId)}`;
          const [notesCount, openDecisions] = await Promise.all([
            teamMember.place.kind === 'project' ? count(client, `${instance}/notes`) : 0,
            count(client, `${instance}/decisions`, decision => openStates.includes(decision.state)),
          ]);
          teamMembers.push({ ...teamMember, goalsOwned: null, notesCount, openDecisions, budgetUsed: null });
        }
      }
      const inaccessibleCollections = denied.map(({ path, error }) => ({ path, status: error.status, error: error.code }));
      return {
        data: { teamMembers, inaccessibleCollections },
        text: table([...identityHeaders, 'Goals owned', 'Notes count', 'Open decisions', 'Budget used'],
          teamMembers.map(teamMember => [...identity(teamMember), teamMember.goalsOwned, teamMember.notesCount, teamMember.openDecisions, teamMember.budgetUsed])),
      };
    },
  },
  'member show': {
    summary: 'Show a team member @handle, including its settings and history.',
    async run({ client }, args) {
      argumentsFor(args, 1, 'show @handle');
      const { path } = await findTeamMember(client, parseHandle(args[0]));
      const result = instanceResult(await client.request('GET', path));
      const { settings, history } = result.data.teamMember;
      return { ...result, text: `${result.text}\nSettings ${JSON.stringify(settings, null, 2)}\nHistory ${JSON.stringify(history, null, 2)}` };
    },
  },
  'member create': {
    summary: 'Create a team member --role R (--project P | --workspace | --installation) [--name N] [--from @handle] [--code C].',
    spec: { role: 'string', project: 'string', workspace: 'boolean', installation: 'boolean', name: 'string', from: 'string', code: 'string' },
    async run({ client }, args, options) {
      argumentsFor(args, 0, 'create --role R (--project P | --workspace | --installation) [--name N] [--from @handle] [--code C]');
      if ([options.project !== undefined, options.workspace, options.installation].filter(Boolean).length !== 1)
        throw usage('invalid-team-member-place', 'Choose exactly one of --project, --workspace or --installation.');
      const roleId = required(options, 'role');
      const displayName = options.name === undefined ? undefined : checkedText(required(options, 'name'), 'name');
      const sourceHandle = options.from === undefined ? null : parseHandle(options.from);
      let place = { kind: 'installation', id: installationId };
      let path = installation;
      if (options.project !== undefined) {
        const project = await projectOf(client, required(options, 'project'));
        place = { kind: 'project', id: project.id };
        path = workspacePath(project.workspaceId);
      } else if (options.workspace) {
        const workspaces = await client.request('GET', '/api/workspaces');
        const workspace = workspaces.find(row => row.isDefault) ?? (workspaces.length === 1 ? workspaces[0] : null);
        if (!workspace) throw usage('workspace-required', 'Set a default workspace in Studio before using --workspace.');
        place = { kind: 'workspace', id: workspace.id };
        path = workspacePath(workspace.id);
      }
      const source = sourceHandle ? (await findTeamMember(client, sourceHandle, [path])).teamMember : null;
      if (source && source.roleId !== roleId)
        throw usage('team-member-copy-role-mismatch', '--role must match the source team member’s Agent role.');
      const body = { roleId, place, displayName, copyFromInstanceId: source?.instanceId };
      if (options.code !== undefined) await confirmCreate(client, required(options, 'code'), path, body);
      const teamMember = await client.request('POST', path, { body });
      return instanceResult(teamMember);
    },
  },
  'member rename': {
    summary: 'Rename a team member @handle [--name N] [--handle @alias].',
    spec: { name: 'string', handle: 'string' },
    async run({ client }, args, options) {
      argumentsFor(args, 1, 'rename @handle [--name N] [--handle @alias]');
      if (options.name === undefined && options.handle === undefined)
        throw usage('missing-option', 'Supply --name, --handle or both.');
      const displayName = options.name === undefined ? undefined : checkedText(required(options, 'name'), 'name');
      const handle = options.handle === undefined ? undefined : parseHandle(options.handle);
      const { path } = await findTeamMember(client, parseHandle(args[0]));
      return instanceResult(await client.request('PUT', `${path}/identity`, { body: { displayName, handle } }));
    },
  },
  ...Object.fromEntries(['pause', 'resume', 'retire'].map(action => [`member ${action}`, {
    summary: `${action[0].toUpperCase() + action.slice(1)} a team member @handle [--reason R].`,
    spec: { reason: 'string' },
    async run({ client }, args, options) {
      argumentsFor(args, 1, `${action} @handle [--reason R]`);
      const reason = options.reason === undefined ? undefined : checkedText(required(options, 'reason'), 'reason');
      const { path } = await findTeamMember(client, parseHandle(args[0]));
      return instanceResult(await client.request('POST', `${path}/${action}`, { body: { reason } }));
    },
  }])),
  'member memory': {
    summary: 'List a project team member’s notes @handle [--kind K].',
    spec: { kind: 'string' },
    async run({ client }, args, { kind }) {
      argumentsFor(args, 1, 'memory @handle [--kind K]');
      if (kind !== undefined && !noteKinds.includes(kind))
        throw usage('invalid-note-kind', `Choose one of ${noteKinds.join(', ')}.`);
      const path = notePath(await findTeamMember(client, parseHandle(args[0])));
      const notes = (await client.request('GET', path)).filter(({ note }) => !kind || note.kind === kind);
      return { data: { notes }, text: table(['ID', 'Kind', 'Source', 'Created', 'Expires', 'Note'],
        notes.map(({ note }) => [note.id, note.kind, note.source, note.created, note.expires ?? 'Never', note.text])) };
    },
  },
  ...Object.fromEntries(['forget', 'promote'].map(action => [`member memory ${action}`, {
    summary: action === 'forget' ? 'Queue deletion of a note @handle N-<n> --reason R.'
      : 'Draft a project rule card from a note @handle N-<n>.',
    spec: action === 'forget' ? { reason: 'string' } : {},
    async run({ client }, args, options) {
      argumentsFor(args, 2, `memory ${action} @handle N-<n>${action === 'forget' ? ' --reason R' : ''}`);
      const [handle, noteId] = args;
      if (!/^N-[1-9][0-9]*$/.test(noteId))
        throw usage('invalid-note-id', 'Use a note ID in the form N-<n>.');
      const reason = action === 'forget' ? checkedText(required(options, 'reason').trim(), 'reason') : undefined;
      if (reason === '') throw usage('missing-option', '--reason is required.');
      const path = notePath(await findTeamMember(client, parseHandle(handle)));
      return changeNote(client, path, noteId, action, reason);
    },
  }])),
  'member decisions': {
    summary: 'Read the decision record for a team member @handle.',
    async run({ client }, args) {
      argumentsFor(args, 1, 'decisions @handle');
      const { path } = await findTeamMember(client, parseHandle(args[0]));
      const decisions = await client.request('GET', `${path}/decisions`);
      return { data: { decisions }, text: table(['ID', 'Kind', 'State', 'Title', 'Outcome', 'Reason', 'Actor', 'At', 'Details', 'Links', 'Measured result'],
        decisions.map(row => [row.id, row.kind, row.state, row.title, row.ownerDecision?.outcome ?? '',
          row.ownerDecision?.reason ?? '', row.ownerDecision?.actor ?? '', row.ownerDecision?.atUtc ?? row.createdAtUtc,
          row.text ?? '', row.links?.join(', ') ?? '', row.measuredResult ?? ''])) };
    },
  },
  'member log': {
    summary: 'Read the log for a team member @handle [--since ISO-DATE-OR-TIMESTAMP].',
    spec: { since: 'string' },
    async run({ client }, args, options) {
      argumentsFor(args, 1, 'log @handle [--since ISO-DATE-OR-TIMESTAMP]');
      const since = options.since === undefined ? null : Date.parse(options.since);
      if (since !== null && (!/^\d{4}-\d{2}-\d{2}(?:T.*(?:Z|[+-]\d{2}:\d{2}))?$/.test(options.since) || !Number.isFinite(since)))
        throw usage('invalid-since', 'Use an ISO date or a timestamp with a time zone for --since.');
      const { path } = await findTeamMember(client, parseHandle(args[0]));
      const entries = [];
      let nameHistory = [];
      let before;
      do {
        const page = await client.request('GET', `${path}/log`, { query: { before } });
        if (before == null) nameHistory = (page.nameHistory ?? [])
          .filter(change => since === null || Date.parse(change.at) >= since);
        entries.push(...page.entries.filter(entry => since === null || Date.parse(entry.event.atUtc) >= since));
        before = page.nextBefore;
      } while (since !== null && before != null);
      const runLog = table(['Sequence', 'At', 'Kind', 'State', 'Occurrence'],
        entries.map(({ sequence, event }) => [sequence, event.atUtc, event.kind, event.state, event.occurrenceKey]));
      const names = nameHistory.length ? table(['At', 'Action', 'Old name', 'New name'],
        nameHistory.map(change => [change.at, change.action, change.oldName, change.newName])) : '';
      return { data: { entries, nextBefore: before, nameHistory }, text: [runLog, names].filter(Boolean).join('\n\n') };
    },
  },
};

export const teamMemberCommands = Object.fromEntries(Object.entries(operations).map(([name, operation]) => [name, {
  ...operation,
  spec: { ...operation.spec, ...ownerSession },
  async run(...args) {
    try { return await operation.run(...args); }
    catch (error) { throw ownerGuidance(error); }
  },
}]));

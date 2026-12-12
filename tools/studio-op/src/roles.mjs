import { positiveInteger, required, usage } from './args.mjs';
import { checkedText } from './commands.mjs';

const enc = encodeURIComponent;

async function workspaceOf(client, options) {
  if (options.workspace !== undefined) return required(options, 'workspace');
  const workspaces = await client.request('GET', '/api/workspaces');
  const workspace = workspaces.find(row => row.isDefault) ?? (workspaces.length === 1 ? workspaces[0] : null);
  if (!workspace) throw usage('workspace-required', 'Choose a workspace with --workspace ID.');
  return workspace.id;
}

function attributeChange(assignment) {
  const [name, raw] = assignment.split(/=(.*)/s, 2);
  switch (name) {
    case 'autonomy':
      if (['A0', 'A1', 'A2'].includes(raw)) return { autonomy: raw };
      throw usage('invalid-role-attribute', 'autonomy must be A0, A1 or A2.');
    case 'riskAppetite':
      if (['low', 'medium', 'high'].includes(raw)) return { riskAppetite: raw };
      throw usage('invalid-role-attribute', 'riskAppetite must be low, medium or high.');
    case 'thoroughness':
    case 'signalThreshold': {
      const bounds = name === 'thoroughness' ? { min: 1, max: 5 } : { min: 0, max: 100 };
      return { [name]: positiveInteger(raw?.trim() || NaN, name, bounds) };
    }
    case 'focus': {
      let focus;
      try { focus = JSON.parse(raw); }
      catch { throw usage('invalid-role-attribute', 'focus requires a JSON object of weights.'); }
      if (!focus || typeof focus !== 'object' || Array.isArray(focus))
        throw usage('invalid-role-attribute', 'focus requires a JSON object of weights.');
      return { focus };
    }
    default:
      throw usage('invalid-role-attribute', 'Choose autonomy, riskAppetite, thoroughness, signalThreshold or focus.');
  }
}

export const roleCommands = {
  'role list': {
    summary: 'List role IDs, titles, states, autonomy, weekly token allowances and last reports [--workspace ID].',
    spec: { workspace: 'string' },
    async run({ client }, positionals, options) {
      if (positionals.length) throw usage('unexpected-argument', 'role list takes --workspace ID.');
      const workspaceId = await workspaceOf(client, options);
      const path = `/api/workspaces/${enc(workspaceId)}/team-members`;
      const [catalogue, reports] = await Promise.all([client.request('GET', path), client.request('GET', `${path}/reports`)]);
      const latest = new Map();
      for (const { teamMemberId, publishedAtUtc } of reports)
        if (!latest.has(teamMemberId) || Date.parse(latest.get(teamMemberId)) < Date.parse(publishedAtUtc))
          latest.set(teamMemberId, publishedAtUtc);
      const roles = catalogue.teamMembers.map(({ id, title, activation, descriptor }) => ({
        id, title, state: activation?.state ?? 'inactive',
        autonomy: (activation ?? descriptor).attributes.autonomy,
        tokensPerWeek: (activation?.allowance ?? descriptor.budget).tokensPerWeek,
        lastReport: latest.get(id) ?? null,
      }));
      return { data: { workspaceId: catalogue.workspaceId, roles }, text: [
        'ID\tTitle\tState\tAutonomy\tTokens per week\tLast report',
        ...roles.map(role => [role.id, role.title, role.state, role.autonomy, role.tokensPerWeek, role.lastReport ?? 'None'].join('\t')),
      ].join('\n') };
    },
  },
  ...Object.fromEntries(['activate', 'pause', 'resume', 'deactivate', 'set'].map(command => [`role ${command}`, {
    summary: `${command === 'set' ? 'Set one attribute on' : command[0].toUpperCase() + command.slice(1)} a role with Owner approval. `
      + `ROLE${command === 'set' ? ' ATTRIBUTE=VALUE' : ''} [--workspace ID] [--reason TEXT] [--approval ID]`,
    spec: { workspace: 'string', reason: 'string', approval: 'string' },
    async run({ client }, [id, assignment, ...rest], options) {
      const set = command === 'set';
      if (!id || rest.length || set !== (assignment !== undefined))
        throw usage('missing-argument', `role ${command} ROLE${set ? ' ATTRIBUTE=VALUE' : ''}`);
      const body = { action: set ? 'attributes' : command };
      if (set) body.attributes = attributeChange(assignment);
      if (options.reason !== undefined) body.reason = checkedText(options.reason, 'reason');
      const headers = options.approval === undefined ? undefined : { 'X-Operator-Approval': required(options, 'approval') };
      const workspaceId = await workspaceOf(client, options);
      const path = `/api/workspaces/${enc(workspaceId)}/team-members`;
      if (command === 'activate' && id === 'steering') {
        const preview = await client.request('GET', `${path}/steering/operator-activation-preview`);
        if (preview.steering) body.steering = preview.steering;
      }
      const result = await client.request('POST', `${path}/${enc(id)}/change-requests`,
        { body, headers, approvalLabel: 'role change' });
      return { data: { id, state: result.state, autonomy: result.attributes.autonomy,
        tokensPerWeek: result.allowance.tokensPerWeek }, text: `Role ${id}: ${result.state} (${result.attributes.autonomy}).` };
    },
  }])),
};

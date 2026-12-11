export const root = '/api/workspaces/ws-test/team-members';
export const approval = 'apr-role-change';
const descriptor = { attributes: { autonomy: 'A0' }, budget: { tokensPerWeek: 120000 } };
const active = { state: 'active', attributes: { autonomy: 'A1' }, allowance: { tokensPerWeek: 80000 } };
export const preview = { projectId: 'PROJ-001', area: 'build.gates', confirmation: 'sha256:fixture-digest' };
export const latestReport = '2026-12-09T08:30:00Z';

export function roleRoutes() {
  let pending;
  return function roles(method, route, body, header, send) {
    if (method === 'GET' && route === '/api/workspaces')
      send(200, [{ id: 'ws-other' }, { id: 'ws-test', isDefault: true }]);
    else if (method === 'GET' && route === root)
      send(200, { workspaceId: 'ws-test', teamMembers: [
        { id: 'cost-controller', title: 'Cost controller', descriptor, activation: active },
        { id: 'steering', title: 'Steering', descriptor, activation: null },
      ] });
    else if (method === 'GET' && route === `${root}/reports`)
      send(200, [latestReport, '2026-12-08T10:00:00Z'].map(publishedAtUtc => ({ teamMemberId: 'cost-controller', publishedAtUtc })));
    else if (method === 'GET' && route === `${root}/steering/operator-activation-preview`)
      send(200, { steering: preview });
    else if (method === 'POST' && route.startsWith(root + '/') && route.endsWith('/change-requests')) {
      if (!header) {
        pending = { route, body };
        send(403, { error: 'approval-required', approvalId: approval, level: 'second-factor',
          operation: 'team-member.change-request', link: `https://studio.example/#/workspace/settings/access?approval=${approval}` });
      } else if (header !== approval || pending?.route !== route || JSON.stringify(pending?.body) !== JSON.stringify(body))
        send(403, { error: 'approval-digest-mismatch' });
      else send(200, { ...active, state: { activate: 'shadow', pause: 'paused', resume: 'active', deactivate: 'inactive' }[body.action] ?? 'active' });
    } else return false;
    return true;
  };
}

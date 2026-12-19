import { test, expect, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from './theme';

const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results';
const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
const oneTimeToken = ['sat', 'tok_e2e', 'one-time-value'].join('.');
const enrollmentCode = ['enr', 'e2e', 'one-time-code'].join('.');
const created = '2026-10-20T09:00:00Z';

const roles = [
  { id: 'owner', displayName: 'Owner', description: 'Break-glass role of the installation. Holds every permission.', permissions: [], bindableScopes: ['workspace'], serviceAccountBindable: false },
  { id: 'admin', displayName: 'Admin', description: 'Runs the workspace or a project: settings, operation, production deploys, secrets.', permissions: [], bindableScopes: ['workspace', 'project'], serviceAccountBindable: true },
  { id: 'developer', displayName: 'Developer', description: 'Works on cards, runs, chats, and documents; deploys outside production.', permissions: [], bindableScopes: ['workspace', 'project', 'environment'], serviceAccountBindable: true },
  { id: 'operator-agent', displayName: 'Operator agent', description: 'Operates the board for a coding agent: reads, lane moves, runs, batch gate, review step models, and stage deploys; no secrets, production approval, access, or installation settings.', permissions: [], bindableScopes: ['workspace', 'project'], serviceAccountBindable: true, userBindable: false },
  { id: 'contributor', displayName: 'Product', description: 'Product role: writes and accepts cards in assigned projects.', permissions: [], bindableScopes: ['project'], serviceAccountBindable: false },
  { id: 'viewer', displayName: 'Viewer', description: 'Reads everything in its scope, secret values excluded.', permissions: [], bindableScopes: ['workspace', 'project', 'environment'], serviceAccountBindable: true },
  { id: 'approver', displayName: 'Approver', description: 'Approves or rejects production releases in its scope.', permissions: [], bindableScopes: ['workspace', 'project', 'environment'], serviceAccountBindable: false },
];

function accessState() {
  return {
    roles,
    permissions: [],
    iamVersion: 1,
    users: [
      { id: 'usr_owner', username: 'robert', displayName: 'Robert', role: 'owner', projects: [], disabled: false, mustChangePassword: false,
        hasFactor: true, factorChangedAt: created },
      { id: 'usr_product', username: 'product.lead', displayName: 'Product Lead', role: 'contributor', projects: ['PROJ-001'], disabled: false, mustChangePassword: false },
    ],
    groups: [{ id: 'grp_web', name: 'Team Website', description: 'Everyone on the website', members: ['usr_product'], createdAt: created }],
    serviceAccounts: [
      { id: 'sa_deploy', name: 'deploy-bot', description: 'Stage deploys from CI', createdAt: created, tokens: [] },
      { id: 'sa_tok_build', name: 'build bot', description: 'Migrated API token.', createdAt: created, origin: 'api-token', createdBy: 'usr_owner', tokens: [
        { id: 'tok_build', name: 'build bot', createdAt: created, expiresAt: '2026-11-19T09:00:00Z', lastUsedAt: null, revokedAt: null },
      ] },
    ],
    bindings: [
      { id: 'rb_owner', principalKind: 'user', principalId: 'usr_owner', role: 'owner', scope: { kind: 'workspace' }, source: 'migration', createdAt: created },
      { id: 'rb_product', principalKind: 'user', principalId: 'usr_product', role: 'contributor', scope: { kind: 'project', project: 'PROJ-001' }, source: 'migration', createdAt: created },
      { id: 'rb_approver', principalKind: 'user', principalId: 'usr_product', role: 'approver', scope: { kind: 'environment', project: 'PROJ-001', environment: 'production' }, source: 'migration', createdAt: created },
      { id: 'rb_group', principalKind: 'group', principalId: 'grp_web', role: 'viewer', scope: { kind: 'project', project: 'PROJ-002' }, source: 'manual', createdAt: created },
      { id: 'rb_bot', principalKind: 'service-account', principalId: 'sa_deploy', role: 'developer', scope: { kind: 'environment', project: 'PROJ-001', environment: 'stage' }, source: 'manual', createdAt: created },
      { id: 'rb_build', principalKind: 'service-account', principalId: 'sa_tok_build', role: 'operator-agent', scope: { kind: 'workspace' }, source: 'migration', createdAt: created },
    ],
    invitations: [] as Array<{ id: string; userId: string; expiresAt: string; used: boolean }>,
  };
}

async function stubNetworkedOwner(page: Page): Promise<ReturnType<typeof accessState>> {
  const state = accessState();
  const owner = { id: 'usr_owner', username: 'robert', displayName: 'Robert', role: 'owner', projects: [], disabled: false, mustChangePassword: false, hasFactor: true };
  const status = { profile: 'networked', bootstrapRequired: false, authenticated: true, user: owner };
  await page.route('**/hubs/v1/studio/negotiate?*', route => json(route, {
    negotiateVersion: 1, connectionId: 'access-e2e', connectionToken: 'access-e2e',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio*', socket => {
    let keepAlive: ReturnType<typeof setInterval> | undefined;
    socket.onClose(() => clearInterval(keepAlive));
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) {
        socket.send('{}\u001e');
        // SignalR accepts keepalive frames only after the handshake reply.
        keepAlive ??= setInterval(() => socket.send('{"type":6}\u001e'), 1000);
      }
    });
  });
  await page.route('**/api/auth/status', route => json(route, status));
  await page.route('**/api/auth/sessions', route => json(route, []));
  await page.route('**/api/v1/studio/auth/status', route => json(route, status));
  await page.route('**/api/projects', route => route.request().method() === 'GET'
    ? json(route, [
      { id: 'PROJ-001', displayName: 'Website', shortCode: 'WEB', workspaceId: 'ws_main', storageLocation: '/w/website', sortOrder: 0 },
      { id: 'PROJ-002', displayName: 'Mobile App', shortCode: 'APP', workspaceId: 'ws_main', storageLocation: '/w/app', sortOrder: 1 },
    ])
    : route.continue());
  await page.route('**/api/auth/iam', route => json(route, state));
  await page.route('**/api/auth/iam/operator-approvals', route => json(route, []));
  await page.route('**/api/auth/users', route => json(route, state.users));
  // Operator agents and standing grants have their own spec (operator-agents.spec.ts); this server answers without them.
  await page.route(url => url.pathname.startsWith('/api/auth/iam/operator-agents') || url.pathname.startsWith('/api/auth/iam/operator-approvals')
    || url.pathname.startsWith('/api/auth/iam/operator-confirmation-levels')
    || url.pathname.startsWith('/api/auth/audit/')
    || url.pathname === '/api/auth/iam/operator-catalogue' || url.pathname.startsWith('/api/auth/iam/standing-grants'),
    route => json(route, { message: 'Not found' }, 404));
  await page.route('**/api/auth/runner-enrollments', route => route.request().method() === 'POST'
    ? json(route, { enrollmentCode, name: 'build-host', scopes: [], expiresAt: '2026-10-20T09:15:00Z' })
    : json(route, []));
  await page.route('**/api/auth/runners', route => json(route, [
    { id: 'runner_coding', name: 'coding-host', createdAt: created, revokedAt: null, credentials: [{ id: 'cred_1', scopes: ['runner.claim'] }] },
  ]));
  await page.route('**/api/auth/invitations', async route => {
    const body = route.request().postDataJSON() as { username: string; displayName: string; bindings: Array<{ role: string; scope: object }> };
    const legacyRole = body.bindings[0]?.role === 'admin' ? 'operator'
      : body.bindings[0]?.role === 'contributor' ? 'contributor' : 'viewer';
    const user = { id: 'usr_new', username: body.username, displayName: body.displayName || body.username, role: legacyRole, projects: ['PROJ-002'], disabled: false, mustChangePassword: true };
    state.users.push(user);
    state.invitations.push({ id: 'inv_new', userId: user.id, expiresAt: '2026-11-12T09:00:00Z', used: false });
    body.bindings.forEach((grant, index) => state.bindings.push({
      id: `rb_new_${index}`, principalKind: 'user', principalId: user.id, role: grant.role, scope: grant.scope as never, source: 'role-assignment', createdAt: created,
    }));
    await json(route, { user, signInLink: '/?invite=inv.e2e-invite', expiresAt: '2026-11-12T09:00:00Z' });
  });
  await page.route('**/api/auth/iam/service-accounts/sa_deploy/tokens', route => {
    state.serviceAccounts[0].tokens = [{ id: 'tok_e2e', name: 'deploy-bot token', createdAt: created, expiresAt: '2027-01-18T09:00:00Z', lastUsedAt: null, revokedAt: null }] as never;
    return json(route, { serviceAccountId: 'sa_deploy', tokenId: 'tok_e2e', token: oneTimeToken, expiresAt: '2027-01-18T09:00:00Z' });
  });
  return state;
}

async function openAccess(page: Page) {
  await page.goto('/#/workspace/settings/access', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  // AGT-5022: the overlay route forwards to the Users page.
  await expect(page).toHaveURL(/#\/users$/, { timeout: 30_000 });
  await expect(page.getByTestId('workspace-access-overlay')).toBeAttached({ timeout: 30_000 });
  const access = page.getByTestId('access-area');
  await expect(access.getByRole('heading', { name: /^People/ })).toBeVisible();
  return access;
}

/** Opens the detail of a grid row; the detail area is the one panel of the page. */
async function openRow(access: Locator, rowTestId: string): Promise<Locator> {
  await access.getByTestId(rowTestId).getByRole('button', { name: /^Open details of/ }).click();
  const panel = access.getByTestId('access-detail-panel');
  await expect(panel).toBeVisible();
  return panel;
}

async function openInvite(access: Locator): Promise<Locator> {
  await access.getByTestId('access-invite-open').click();
  const invite = access.getByTestId('access-invite-form');
  await expect(invite).toBeVisible();
  return invite;
}


export { stubNetworkedOwner, openAccess };

import { test, expect, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setSettledTheme, setTheme } from '../helpers/theme';

const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results';
const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
const oneTimeToken = ['sat', 'tok_e2e', 'one-time-value'].join('.');
const enrollmentCode = ['enr', 'e2e', 'one-time-code'].join('.');
const reporterSecret = ['dpr', 'rpt_e2e', 'one-time-secret'].join('.');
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
    reporterTokens: [
      { id: 'rpt_stage', name: 'stage deploy chain', scopes: ['deploy.report'], createdAt: '2026-12-02T08:00:00Z', createdBy: 'usr_owner',
        expiresAt: null, lastUsedAt: null, revokedAt: null },
    ] as Array<Record<string, unknown>>,
  };
}

function optionalOperatorRoute(url: URL): boolean {
  return url.pathname.startsWith('/api/auth/iam/operator-agents') || url.pathname.startsWith('/api/auth/iam/operator-approvals')
    || url.pathname.startsWith('/api/auth/iam/operator-confirmation-levels')
    || url.pathname.startsWith('/api/auth/audit/')
    || url.pathname === '/api/auth/iam/operator-catalogue' || url.pathname.startsWith('/api/auth/iam/standing-grants');
}

async function stubNetworkedOwner(page: Page, hasPasskey = false): Promise<ReturnType<typeof accessState>> {
  const state = accessState();
  const owner = { id: 'usr_owner', username: 'robert', displayName: 'Robert', role: 'owner', projects: [], disabled: false, mustChangePassword: false, hasFactor: true, hasPasskey };
  const status = { profile: 'networked', bootstrapRequired: false, authenticated: true, user: owner };
  // The operator batch sheet loads once the area renders; keep it off the real
  // backend, whose 401 would sign the stubbed Owner out.
  await page.route('**/api/auth/iam/operator-batches', route => json(route, []));
  await page.route('**/hubs/v1/studio/negotiate?*', route => json(route, {
    negotiateVersion: 1, connectionId: 'access-e2e', connectionToken: 'access-e2e',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio*', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/auth/status', route => json(route, status));
  await page.route('**/api/auth/sessions', route => json(route, []));
  await page.route('**/api/auth/confirming-devices', route => json(route, { devices: [], hasSecurityKey: false, requests: [] }));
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
  await page.route(optionalOperatorRoute,
    route => json(route, { message: 'Not found' }, 404));
  // Host-started enrollment requests (AGT-4482): none waiting. Unstubbed, the read answers 401 and signs the stubbed Owner out.
  await page.route('**/api/auth/runner-enrollment-requests', route => json(route, []));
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
  const usageTokens: Array<Record<string, unknown>> = [];
  await page.route('**/api/usage-reader-tokens', route => {
    if (route.request().method() !== 'POST') return json(route, usageTokens);
    const body = route.request().postDataJSON() as { project: string; name: string };
    const token = { id: 'usage-e2e', ...body, revokedAt: null };
    usageTokens.push(token);
    return json(route, { token, secret: ['usr', 'usage-e2e', 'one-time'].join('.') });
  });
  await page.route('**/api/usage-reader-tokens/*', route => {
    usageTokens.splice(0, usageTokens.length);
    return route.fulfill({ status: 204 });
  });
  // Deploy reporter tokens (AGT-5137): the Owner lists, issues and revokes them.
  await page.route('**/api/instance/deploy/reporter-tokens', route => {
    if (route.request().method() !== 'POST') return json(route, state.reporterTokens);
    const body = route.request().postDataJSON() as { name: string; expiresAt: string | null; scopes: string[] };
    const token = { id: 'rpt_e2e', name: body.name, scopes: body.scopes, createdAt: '2026-12-16T09:00:00Z', createdBy: 'usr_owner',
      expiresAt: body.expiresAt, lastUsedAt: null, revokedAt: null };
    state.reporterTokens.push(token);
    return json(route, { token, secret: reporterSecret });
  });
  await page.route('**/api/instance/deploy/reporter-tokens/*', route => {
    const id = new URL(route.request().url()).pathname.split('/').pop();
    state.reporterTokens = state.reporterTokens.map(token => token.id === id ? { ...token, revokedAt: '2026-12-16T09:05:00Z' } : token);
    return route.fulfill({ status: 204 });
  });
  return state;
}

async function openAccess(page: Page, origin = '') {
  await page.goto(origin + '/#/workspace/settings/access', { waitUntil: 'domcontentloaded', timeout: 30_000 });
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

test('a second invitation hides the first one-use link while pending', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);
  const invite = await openInvite(access);
  await invite.getByTestId('access-invite-username').fill('first.contributor');
  await invite.getByTestId('access-grant-project').selectOption('PROJ-001');
  await invite.getByTestId('access-grant-role').selectOption('contributor');
  await invite.getByTestId('access-invite-submit').click();
  await expect(invite.getByTestId('access-invite-link')).toContainText('/?invite=inv.e2e-invite');

  let finishSecond!: () => void;
  const secondResponse = new Promise<void>(resolve => { finishSecond = resolve; });
  await page.route('**/api/auth/invitations', async route => {
    await secondResponse;
    await json(route, {
      user: { id: 'usr_reviewer', username: 'second.reviewer', displayName: 'Second Reviewer', role: 'viewer', projects: ['PROJ-001'], disabled: false, mustChangePassword: true },
      signInLink: '/?invite=inv.second-reviewer', expiresAt: '2026-11-12T09:00:00Z',
    });
  });
  await invite.getByTestId('access-invite-username').fill('second.reviewer');
  await invite.getByTestId('access-grant-role').selectOption('viewer');
  await invite.getByTestId('access-invite-submit').click();
  await expect(invite.getByTestId('access-invite-link')).toHaveCount(0);
  await expect(invite.getByTestId('access-invite-link-copy')).toHaveCount(0);
  await expect(invite.getByTestId('access-invite-pending')).toContainText('second.reviewer');
  await expect(invite.getByTestId('access-invite-pending')).toContainText('Viewer');
  await expect(invite.getByTestId('access-invite-submit')).toBeDisabled();
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await invite.getByTestId('access-invite-pending').scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `invite-second-pending-1280-${theme}.png`) });
  }
  finishSecond();
  await expect(invite.getByTestId('access-invite-pending')).toHaveCount(0);
  await expect(invite.getByTestId('access-invite-link')).toContainText('/?invite=inv.second-reviewer');
});

test('creating an API token asks for the second factor over the form and keeps its entries', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  let confirmed = false;
  await page.route('**/api/auth/step-up', route => {
    confirmed = route.request().postDataJSON().code === '123456';
    return confirmed ? route.fulfill({ status: 204 }) : json(route, { error: 'invalid-second-factor', message: 'The second factor is invalid.' }, 401);
  });
  await page.route('**/api/auth/api-tokens', route => confirmed
    ? json(route, { token: { id: 'tok_new', name: 'nightly report', expiresAt: '2027-01-27T09:00:00Z' }, secret: ['api', 'tok_new', 'once'].join('.') })
    : json(route, { error: 'step-up-required', message: 'Verify first.' }, 403));
  const access = await openAccess(page);
  await access.getByTestId('access-api-token-open').click();
  const form = access.getByTestId('access-api-token-form');
  await form.getByTestId('access-api-token-name').fill('nightly report');
  await form.getByTestId('access-api-token-role-viewer').check();
  await form.getByTestId('access-api-token-all-projects').uncheck();
  await form.getByTestId('access-api-token-project-PROJ-002').check();
  const scrolled = () => page.evaluate(() => [...document.querySelectorAll('*')].filter(element => element.scrollTop > 0)
    .map(element => `${element.tagName}.${element.className}: ${element.scrollTop}`));
  await form.getByTestId('access-api-token-create').scrollIntoViewIfNeeded();
  const before = await scrolled();
  await form.getByTestId('access-api-token-create').click();

  const dialog = page.getByRole('dialog', { name: 'Confirm this change' });
  await expect(dialog.getByTestId('step-up-action')).toHaveText('You confirm: create the API token nightly report with the role Viewer for Mobile App.');
  const code = dialog.getByLabel('Authenticator or recovery code');
  const confirm = dialog.getByRole('button', { name: 'Confirm', exact: true });
  await expect(code).toBeFocused();
  expect(await scrolled(), 'the page behind does not move').toEqual(before);
  mkdirSync(resultDir, { recursive: true });
  const capture = async (name: string) => {
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      await expect(confirm).toBeInViewport();
      const box = (await dialog.boundingBox())!;
      expect(Math.abs(box.x - (width - box.x - box.width)), 'the dialog is centred').toBeLessThanOrEqual(1);
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
      if (width === 390) {
        for (const control of [code, confirm, dialog.getByRole('button', { name: 'Cancel' })])
          expect((await control.boundingBox())!.height, 'a finger hits the control').toBeGreaterThanOrEqual(44);
      }
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(resultDir, `${name}-${width}-${theme}.png`) });
      }
    }
  };
  await capture('access-step-up-dialog');
  await code.fill('000000');
  await confirm.click();
  await expect(dialog.getByRole('alert')).toContainText('The code is incorrect.');
  await expect(code, 'the next code can be typed at once').toBeFocused();
  await capture('access-step-up-dialog-refused');
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0);
  await expect(form.getByTestId('access-api-token-name')).toHaveValue('nightly report');
  await expect(form.getByTestId('access-api-token-role-viewer')).toBeChecked();
  await expect(form.getByTestId('access-api-token-project-PROJ-002')).toBeChecked();
  await expect(access.getByTestId('access-error')).toHaveCount(0);

  await form.getByTestId('access-api-token-create').click();
  await code.fill('123456');
  await confirm.click();
  await expect(access.getByTestId('access-api-token-issued')).toContainText('nightly report');
  expect(pageErrors).toEqual([]);
});

test('Owner issues a deploy reporter token for quick changes, sees its secret once and revokes it', async ({ page }) => {
  const leaks: string[] = [];
  page.on('console', message => {
    if (message.text().includes(reporterSecret)) leaks.push(message.type());
  });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);
  const section = access.getByTestId('access-deploy-reporter-tokens-section');
  const panel = access.getByTestId('access-detail-panel');
  const capture = async (view: string, target: Locator) => {
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        await target.evaluate(node => node.scrollIntoView({ block: 'center', behavior: 'instant' }));
        expect(await target.evaluate(node => node.scrollWidth <= node.clientWidth + 1)).toBe(true);
        await page.screenshot({ path: join(resultDir, view, `after-${width}-${theme}.png`), animations: 'disabled', caret: 'hide' });
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
  };
  await expect(section.getByTestId('access-deploy-reporter-token-rpt_stage')).toContainText('stage deploy chain');
  await section.getByTestId('access-deploy-reporter-token-open').click();
  const use = panel.getByRole('combobox', { name: 'Use', exact: true });
  await expect(use).toHaveValue('deploy.report');
  await use.press('ArrowDown');
  await expect(use).toHaveValue('quick');
  await panel.getByTestId('access-deploy-reporter-token-name').fill('studio-quick');
  await panel.getByTestId('access-deploy-reporter-token-expiry').fill('2027-06-30');
  await use.focus();
  await capture('form', panel);
  await panel.getByTestId('access-deploy-reporter-token-issue').click();
  const issued = panel.getByTestId('access-deploy-reporter-token-issued');
  await expect(issued).toContainText('This secret is shown only now.');
  await expect(issued.getByTestId('access-deploy-reporter-token-issued-value')).toHaveText(reporterSecret);
  await expect(issued).toContainText('STUDIO_QUICK_TOKEN=<secret>');
  await expect(issued).toContainText('/etc/agent-studio/studio-quick.env');
  await capture('secret', panel);
  await issued.getByTestId('access-deploy-reporter-token-issued-done').click();
  await expect(page.getByText(reporterSecret)).toHaveCount(0);
  const rows = section.locator('[data-testid^="access-deploy-reporter-token-rpt_"]');
  await expect(rows).toHaveCount(2);
  await expect(rows.first()).toContainText('studio-quick');
  await expect(rows.first()).toContainText('30 Jun 2027');
  await expect(rows.first()).toContainText('Created by Robert');
  await expect(rows.first()).toContainText('Put quick changes live');
  await expect(rows.last()).toContainText('Report deploys');
  await capture('list', section);

  await section.getByTestId('access-deploy-reporter-token-revoke-rpt_e2e').click();
  const dialog = page.getByTestId('confirm-dialog');
  await expect(dialog).toContainText('Revoke studio-quick?');
  await expect(dialog).toContainText('A quick change that is already live stays live.');
  await capture('revoke', dialog);
  await dialog.getByRole('button', { name: 'Revoke token' }).click();
  await expect(rows).toHaveCount(1);
  await expect(section.getByTestId('access-deploy-reporter-token-rpt_e2e')).toHaveCount(0);
  expect(leaks).toEqual([]);
  expect(await page.evaluate(secret => [localStorage, sessionStorage].some(storage =>
    JSON.stringify(storage).includes(secret)), reporterSecret)).toBe(false);
});

test('Owner sees factor changes and verifies the current factor before replacement', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  await page.route('**/api/auth/audit/factors', route => json(route, [{
    sequence: 1, at: created, actor: 'human:usr_owner', session: 'session-1',
    operation: 'factor.bound', target: 'user:usr_owner',
  }]));
  await page.route('**/api/auth/step-up', route => json(route, {}));
  await page.route('**/api/auth/totp/start', route => json(route, { secret: 'TESTSECRET' }));
  const access = await openAccess(page);
  await expect(access.getByTestId('access-user-robert')).toContainText('Registered, 20 Oct 2026');
  await expect(access.getByTestId('factor-activity')).toContainText('factor.bound');
  await expect(access.getByTestId('factor-activity')).toContainText('20 Oct 2026, 09:00 UTC');
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await access.getByTestId('access-user-robert').scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `owner-factor-access-${theme}.png`) });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  await access.getByTestId('access-user-robert').scrollIntoViewIfNeeded();
  await expect(access.getByTestId('access-user-robert').getByText('Registered, 20 Oct 2026')).toBeInViewport();
  await page.screenshot({ path: join(resultDir, 'owner-factor-access-390px.png') });
  await page.setViewportSize({ width: 1440, height: 900 });
  // The Owner's own sessions and second factors sit in the People section head.
  const own = access.locator('#access-people');
  await own.getByTestId('session-manager-toggle').click();
  await own.getByRole('button', { name: 'Add authenticator' }).click();
  const challenge = access.getByTestId('enrollment-step-up');
  await expect(challenge.getByTestId('step-up-action')).toHaveText('You confirm: add an authenticator to your account.');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await challenge.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `owner-factor-step-up-${theme}.png`) });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  await challenge.scrollIntoViewIfNeeded();
  await expect(challenge.getByRole('button', { name: 'Verify', exact: true })).toBeInViewport();
  await page.screenshot({ path: join(resultDir, 'owner-factor-step-up-390px.png') });
  await page.setViewportSize({ width: 1440, height: 900 });
  await expect(access.getByTestId('session-totp-secret')).toHaveCount(0);
  await challenge.getByLabel('Authenticator or recovery code').fill('123456');
  await challenge.getByRole('button', { name: 'Verify', exact: true }).click();
  await expect(access.getByTestId('session-totp-secret')).toHaveText('TESTSECRET');
});

test('disabling a user confirms in place that open sessions end', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const state = await stubNetworkedOwner(page);
  let updates = 0;
  await page.route('**/api/auth/users/usr_product', route => {
    updates++;
    state.users[1].disabled = true;
    return json(route, state.users[1]);
  });
  const access = await openAccess(page);
  const panel = await openRow(access, 'access-user-product.lead');
  await panel.getByTestId('access-user-toggle-product.lead').click();
  const confirm = panel.getByTestId('access-user-toggle-product.lead-panel');
  await expect(confirm).toContainText('Open sessions of Product Lead end immediately');
  expect(updates).toBe(0);
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultDir, `access-disable-confirm-${theme}.png`) });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(confirm).toBeVisible();
  await page.screenshot({ path: join(resultDir, 'access-disable-confirm-390.png') });
  await panel.getByTestId('access-user-toggle-product.lead-cancel').click();
  await expect(confirm).toHaveCount(0);
  expect(updates).toBe(0);
  await panel.getByTestId('access-user-toggle-product.lead').click();
  await panel.getByTestId('access-user-toggle-product.lead-confirm').click();
  await expect(access.getByTestId('access-user-status-product.lead')).toContainText('Disabled');
  expect(updates).toBe(1);
});

test('owner sees users, groups, service accounts with API tokens, runners, and role bindings per scope', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);

  await expect(access.getByTestId('access-outline-access-bindings')).toContainText('6');
  const product = access.getByTestId('access-user-product.lead');
  await expect(product.getByRole('group', { name: 'Product · Website', exact: true })).toBeAttached();
  await expect(product.getByRole('group', { name: 'Viewer · Mobile App', exact: true })).toBeAttached();
  await expect(access.getByTestId('access-scope-workspace')).toContainText('Owner');
  await expect(access.getByTestId('access-scope-environment:proj-001/production')).toContainText('Approver');
  await expect(access.getByTestId('access-scope-environment:proj-001/stage')).toContainText('deploy-bot');
  await expect(access.getByTestId('access-group-grp_web')).toContainText('Product Lead');
  await expect(access.getByTestId('access-api-tokens').getByTestId('access-service-account-sa_tok_build')).toContainText('build bot');
  await expect(access.getByTestId('access-service-accounts').getByTestId('access-service-account-sa_tok_build')).toHaveCount(0);
  await expect(access.getByTestId('access-runner-runner_coding')).toContainText('coding-host');

  // The group role of a person is named with its group in the detail.
  const panel = await openRow(access, 'access-user-product.lead');
  await expect(panel.getByTestId('access-binding-rb_group')).toContainText('Through the group Team Website');
  await page.keyboard.press('Escape');

  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await access.getByTestId('access-outline').scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `access-area-1440-${theme}.png`) });
    await access.getByTestId('access-bindings').scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `access-area-1440-${theme}-bindings.png`) });
  }
});

test('people stack with status and the row menu visible at 390 px in both themes', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);
  const users = access.getByTestId('access-users');
  const product = access.getByTestId('access-user-product.lead');

  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await users.scrollIntoViewIfNeeded();
    await expect(product.getByTestId('access-user-status-product.lead')).toBeVisible();
    for (const control of [product.getByRole('button', { name: 'Open details of Product Lead' }), product.getByRole('button', { name: 'Actions for Product Lead' })]) {
      await expect(control).toBeVisible();
      const box = await control.boundingBox();
      expect(box).not.toBeNull();
      expect(box!.x).toBeGreaterThanOrEqual(0);
      expect(box!.x + box!.width).toBeLessThanOrEqual(390);
    }
    expect(await users.evaluate(table => table.scrollWidth <= table.clientWidth + 1)).toBe(true);
    await page.screenshot({ path: join(resultDir, `access-users-390-${theme}.png`) });
  }
  // Every action of the person is in the detail, which covers the phone as a sheet.
  const panel = await openRow(access, 'access-user-product.lead');
  for (const name of ['Sessions', 'Reset password', 'Disable user']) {
    const button = panel.getByRole('button', { name, exact: true });
    await button.scrollIntoViewIfNeeded();
    const box = await button.boundingBox();
    expect(box!.x).toBeGreaterThanOrEqual(0);
    expect(box!.x + box!.width).toBeLessThanOrEqual(390);
  }
});

test('an operator API token shows its operator-agent role in both themes', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);

  const token = access.getByTestId('access-service-account-sa_tok_build');
  await expect(token.getByRole('group', { name: 'Operator agent · Workspace', exact: true })).toBeVisible();
  await expect(token).not.toContainText('Admin');
  const panel = await openRow(access, 'access-service-account-sa_tok_build');
  await expect(panel).toHaveAccessibleName('API token: build bot');
  await expect(panel.getByTestId('access-api-token-role-sa_tok_build')).toContainText('Role: Operator agent');

  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await token.scrollIntoViewIfNeeded();
    await token.screenshot({ path: join(resultDir, `access-operator-token-role-${theme}.png`) });
    await page.screenshot({ path: join(resultDir, `access-operator-token-role-1440-${theme}.png`) });
  }
});

test('owner verifies a second factor before revoking another user session', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  let stepUpCount = 0;
  let revokeCount = 0;
  await page.route('**/api/auth/users/usr_product/sessions', route => json(route, [{
    id: 'session-product', device: 'Product browser', address: 'Example address',
    createdAt: created, lastUseAt: created, current: false,
  }]));
  await page.route('**/api/auth/step-up', route => {
    expect(route.request().postDataJSON()).toEqual({ code: '123456', purpose: {
      action: 'session.revoke', method: 'POST', path: '/api/auth/users/usr_product/sessions/revoke-others', query: '', body: '{}' } });
    stepUpCount++;
    return json(route, { verified: true });
  });
  await page.route('**/api/auth/users/usr_product/sessions/revoke-others', route => {
    revokeCount++;
    return json(route, { revoked: true });
  });
  const access = await openAccess(page);
  const panel = await openRow(access, 'access-user-product.lead');
  await panel.getByTestId('session-manager-toggle').click();
  await panel.getByRole('button', { name: 'Revoke all other sessions' }).click();
  const challenge = access.getByTestId('session-step-up');
  await expect(challenge.getByTestId('step-up-action')).toHaveText('You confirm: revoke all other sessions of this user.');
  expect(revokeCount).toBe(0);
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await challenge.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `session-step-up-${theme}--mocked.png`) });
  }
  await challenge.getByLabel('Authenticator or recovery code').fill('123456');
  await challenge.getByRole('button', { name: 'Verify and revoke' }).click();
  await expect(challenge).toHaveCount(0);
  expect(stepUpCount).toBe(1);
  expect(revokeCount).toBe(1);
});

test('owner invites a developer through the invitation flow and issues a service-account token once', async ({ page }) => {
  await page.setViewportSize({ width: 1920, height: 1080 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);

  const invite = await openInvite(access);
  await invite.getByTestId('access-invite-username').fill('new.developer');
  await invite.getByTestId('access-invite-display-name').fill('New Developer');
  await invite.getByTestId('access-grant-project').selectOption('PROJ-002');
  await invite.getByTestId('access-grant-role').selectOption('developer');
  await invite.getByTestId('access-invite-submit').click();
  await expect(invite.getByTestId('access-invite-link')).toContainText('/?invite=inv.e2e-invite');
  await expect(invite.getByTestId('access-invite-link')).toContainText('works once');
  await expect(invite.getByTestId('access-invite-link')).toContainText('second factor is recommended');
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await invite.getByTestId('access-invite-link-copy').click();
  await expect(invite.getByTestId('access-invite-link-copy')).toHaveText('Copied');
  expect(await page.evaluate(() => navigator.clipboard.readText())).toContain('/?invite=inv.e2e-invite');
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await invite.getByTestId('access-invite-link').scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, `invite-result-${width}-${theme}.png`) });
    }
  }
  await page.setViewportSize({ width: 1920, height: 1080 });
  await expect(access.getByTestId('access-user-new.developer').getByRole('group', { name: 'Developer · Mobile App', exact: true })).toBeVisible();
  await expect(access.getByTestId('access-user-new.developer')).toContainText('Invited');

  const panel = await openRow(access, 'access-service-account-sa_deploy');
  await panel.getByTestId('access-token-create-sa_deploy').click();
  await expect(panel.getByTestId('access-token-issued')).toContainText(oneTimeToken);
  await setTheme(page, 'dark');
  await page.screenshot({ path: join(resultDir, 'access-area-1920-dark-invite-and-token.png'), fullPage: true });
  await panel.getByTestId('access-token-issued-done').click();
  await expect(access).not.toContainText(oneTimeToken);
  await expect(panel.getByTestId('access-token-list')).toContainText('deploy-bot token');

  await access.getByTestId('access-enrollment-open').click();
  await panel.getByTestId('access-enrollment-kind').selectOption('coding');
  await panel.getByTestId('access-enrollment-name').fill('build-host');
  await panel.getByTestId('access-enrollment-create').click();
  await expect(panel.getByTestId('access-enrollment-code')).toContainText(enrollmentCode);
  await access.getByTestId('access-runners').scrollIntoViewIfNeeded();
  await setTheme(page, 'light');
  await page.screenshot({ path: join(resultDir, 'access-area-1920-light-runners.png'), fullPage: true });
});

test('invitee sees who invited them, their project and role, then a recommended factor', async ({ page }) => {
  const token = ['inv', 'e2e-invite'].join('.');
  const user = { id: 'usr_product', username: 'carla', displayName: 'Carla', role: 'contributor',
    projects: ['PROJ-001'], disabled: false, mustChangePassword: false };
  await page.route('**/api/auth/status', route => json(route, {
    profile: 'networked', bootstrapRequired: false, authenticated: false, user: null,
  }));
  await page.route('**/api/v1/studio/auth/invite/preview?*', route => json(route, {
    username: 'carla', displayName: 'Carla', inviter: 'Robert', role: 'Product',
    projects: ['Website'], expiresAt: '2026-11-12T09:00:00Z', secondFactorRequired: false,
  }));
  await page.route('**/api/v1/studio/auth/invite/accept', route => json(route, {
    profile: 'networked', bootstrapRequired: false, authenticated: true, user, secondFactorEnrollmentRequired: false,
  }));
  await page.goto(`/?invite=${encodeURIComponent(token)}`, { waitUntil: 'domcontentloaded' });
  await expect(page.getByTestId('invitation-context')).toContainText('Robert invited Carla (carla) to Website as Product');
  await expect(page.getByTestId('auth-gate')).toContainText('recommended second factor');
  mkdirSync(resultDir, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(resultDir, `invite-landing-${width}-${theme}.png`) });
    }
  }
  await page.getByLabel('New password').fill('long enough password');
  await page.getByRole('button', { name: 'Accept invitation' }).click();
  await expect(page.getByTestId('factor-skip')).toBeVisible();
  await expect(page.getByTestId('auth-gate')).toContainText('recommended to protect your account');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultDir, `invite-factor-prompt-${theme}.png`) });
  }
});

test('a denied reload clears cached access data and the issued token', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);
  const panel = await openRow(access, 'access-service-account-sa_deploy');
  await panel.getByTestId('access-token-create-sa_deploy').click();
  await expect(panel.getByTestId('access-token-issued')).toContainText(oneTimeToken);

  await page.route('**/api/auth/iam', route => json(route, { message: 'Denied Access' }, 403));
  await access.getByTestId('access-reload').click();
  await expect(access.getByTestId('access-error')).toContainText('cannot view access settings');
  await expect(access.getByTestId('access-users')).toHaveCount(0);
  await expect(access.getByTestId('access-detail-panel')).toHaveCount(0);
  await expect(access.getByTestId('access-token-issued')).toHaveCount(0);
  await expect(access).not.toContainText(oneTimeToken);

  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultDir, `access-area-denied-1440-${theme}.png`) });
  }
});

test('owner binds runners to projects and sees credential expiry and pre-binding notices', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.clock.setFixedTime(new Date('2026-11-02T09:00:00Z'));
  await stubNetworkedOwner(page);
  const runners = [
    { id: 'runner_web', name: 'web-host', createdAt: created, revokedAt: null, projects: ['PROJ-001'],
      credentials: [{ id: 'cred_web', scopes: ['runner.claim'], expiresAt: '2026-11-30T09:00:00Z' }] },
    { id: 'runner_soon', name: 'review-host', createdAt: created, revokedAt: null, projects: ['PROJ-002'],
      credentials: [{ id: 'cred_soon', scopes: ['runner.claim'], expiresAt: '2026-11-06T09:00:00Z' }] },
    { id: 'runner_old', name: 'old-host', createdAt: created, revokedAt: null, projects: ['*'],
      projectsNotice: 'Enrolled before project binding: holds all projects until you choose its projects.',
      credentials: [{ id: 'cred_old', scopes: ['runner.claim'], expiresAt: null,
        expiryNotice: 'No expiry: issued before the 30-day default. Rotate it to adopt the default.' }] },
  ];
  const enrollmentBodies: unknown[] = [];
  const projectUpdates: unknown[] = [];
  await page.route('**/api/auth/runners', route => json(route, runners));
  await page.route('**/api/auth/runners/runner_old/projects', async route => {
    projectUpdates.push(route.request().postDataJSON());
    runners[2] = { ...runners[2], projects: ['PROJ-002'], projectsNotice: undefined as never };
    await json(route, runners[2]);
  });
  await page.route('**/api/auth/runner-enrollments', route => {
    if (route.request().method() !== 'POST') return json(route, []);
    enrollmentBodies.push(route.request().postDataJSON());
    return json(route, { enrollmentCode, name: 'build-host', scopes: [], expiresAt: '2026-11-02T09:15:00Z', projects: ['PROJ-001'] });
  });
  const access = await openAccess(page);
  const list = access.getByTestId('access-runners');
  const panel = access.getByTestId('access-detail-panel');

  await expect(list.getByTestId('access-runner-projects-runner_web')).toContainText('Website');
  await expect(list.getByTestId('access-runner-expiry-runner_web')).toContainText('Expires 30 Nov 2026');
  await expect(list.getByTestId('access-runner-expiry-runner_soon')).toContainText('Expires in 4 days');
  await expect(list.getByTestId('access-runner-projects-runner_old')).toContainText('Before binding');
  await expect(list.getByTestId('access-runner-expiry-runner_old')).toContainText('No expiry');

  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await list.scrollIntoViewIfNeeded();
    await list.screenshot({ path: join(resultDir, `access-runner-binding-1440-${theme}.png`) });
  }

  await access.getByTestId('access-enrollment-open').click();
  await panel.getByTestId('access-enrollment-kind').selectOption('coding');
  await expect(panel.getByTestId('access-enrollment-no-project')).toContainText('claims and reads nothing');
  await panel.getByTestId('access-enrollment-name').fill('build-host');
  await panel.getByTestId('access-enrollment-project-PROJ-001').check();
  await panel.getByTestId('access-enrollment-create').click();
  await expect(panel.getByTestId('access-enrollment-code')).toContainText('expires 30 days after enrollment');
  expect(enrollmentBodies).toEqual([{ name: 'build-host', projects: ['PROJ-001'], scopes: [
    'runner.claim', 'runner.lease', 'runner.logs', 'runner.events', 'runner.artifacts', 'runner.completion', 'repository.write',
  ] }]);

  await openRow(access, 'access-runner-runner_old');
  await expect(panel).toContainText('Rotate it to adopt the default');
  await panel.getByTestId('access-runner-edit-projects-runner_old').click();
  await panel.getByTestId('access-runner-project-runner_old-PROJ-002').check();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await panel.getByTestId('access-runner-project-editor-runner_old').scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `access-runner-project-editor-1440-${theme}.png`) });
  }
  await panel.getByTestId('access-runner-save-projects-runner_old').click();
  await expect(panel.getByTestId('access-runner-project-editor-runner_old')).toHaveCount(0);
  expect(projectUpdates).toEqual([{ projects: ['PROJ-002'] }]);
  await expect(list.getByTestId('access-runner-projects-runner_old')).toContainText('Mobile App');
  await expect(list.getByTestId('access-runner-projects-runner_old')).not.toContainText('Before binding');
});

test('Owner issues and revokes a project usage reader token', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);
  const section = access.getByTestId('access-usage-reader-tokens-section');
  const pageErrors: string[] = [];
  const consoleErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => {
    if (message.type() !== 'error') return;
    // The owner stub deliberately refuses the optional operator-agent poll.
    const expectedOptionalPoll = message.location().url.endsWith('/api/auth/iam/operator-agents')
      && message.text().includes('404 (Not Found)');
    if (!expectedOptionalPoll) consoleErrors.push(message.text());
  });
  const project = access.getByTestId('usage-reader-project');
  await project.selectOption('PROJ-001');
  await access.getByTestId('usage-reader-name').fill('Website usage');
  await access.getByTestId('usage-reader-issue').click();
  const issued = access.getByTestId('access-usage-reader-issued');
  await expect(issued).toContainText('This secret is shown only now.');
  mkdirSync(resultDir, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 1440 ? 900 : 844 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await issued.scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, `usage-reader-${width}-${theme}.png`) });
      expect(await section.evaluate(node => node.scrollWidth <= node.clientWidth + 1)).toBe(true);
    }
  }
  await issued.getByTestId('access-usage-reader-issued-done').click();
  await expect(issued).toHaveCount(0);
  for (const width of [390, 1440]) {
    await page.setViewportSize({ width, height: width === 1440 ? 900 : 844 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await section.scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, `usage-reader-list-${width}-${theme}.png`) });
      expect(await section.evaluate(node => node.scrollWidth <= node.clientWidth + 1)).toBe(true);
    }
  }
  await access.getByTestId('usage-reader-revoke-usage-e2e').click();
  await page.getByTestId('confirm-dialog').getByRole('button', { name: 'Revoke token' }).click();
  await expect(access.getByTestId('usage-reader-revoke-usage-e2e')).toHaveCount(0);
  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test('confirming device views', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const request = {
    id: 'a'.repeat(32), method: 'POST', path: '/api/auth/api-tokens', query: '', action: 'api-token.create',
    body: JSON.stringify({ name: 'Release reports', role: 'viewer', projects: ['PROJ-001'] }),
    expiresAt: '2026-12-29T14:35:00Z',
  };
  let marked = false;
  let waiting = true;
  let received = '';
  let lastConfirmation = '';
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubNetworkedOwner(page);
  await page.route('**/api/auth/iam/operator-approvals', route => json(route, []));
  await page.route('**/api/auth/step-up', route => {
    lastConfirmation = route.request().postDataJSON().purpose?.confirmationId;
    return route.fulfill({ status: 204 });
  });
  await page.route('**/api/auth/confirming-devices', route => {
    if (route.request().method() === 'POST') {
      return json(route, { error: 'confirming-device-required', message: 'Confirm this on your confirming device.' }, 409);
    }
    return json(route, {
      devices: marked ? [{ id: 'browser', markedAt: created, current: true }] : [],
      hasSecurityKey: false, requests: marked && waiting ? [request] : [],
    });
  });
  await page.route('**/api/auth/api-tokens', route => {
    received = route.request().postData() ?? '';
    waiting = false;
    return route.fulfill({ status: 204 });
  });
  await page.route('**/api/auth/sessions', route => json(route, [{
    id: 'current', current: true, device: 'This browser', address: 'Local connection', createdAt: created, lastUseAt: created,
  }]));
  await page.setViewportSize({ width: 1440, height: 900 });
  const access = await openAccess(page);
  // Check console errors throughout the interaction after the shared Owner fixture boots.
  page.on('console', message => {
    if (message.type() !== 'error') return;
    const url = message.location().url;
    if (url.endsWith('/api/auth/confirming-devices') && message.text().includes('409')) return;
    if (url && optionalOperatorRoute(new URL(url)) && message.text().includes('404')) return;
    errors.push(url + ' ' + message.text());
  });
  const own = access.locator('#access-people');
  await expect(access.getByText(/No confirming device is set/)).toBeVisible();
  const pictures = process.env.JOB_RESULTS_DIR ?? resultDir;
  for (const view of ['devices', 'waiting', 'approvals']) mkdirSync(join(pictures, view), { recursive: true });
  const capture = async (view: string) => {
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        if (view === 'devices' && width === 390) {
          const verify = await panel.getByRole('button', { name: 'Verify and continue' }).boundingBox();
          const cancel = await panel.getByRole('button', { name: 'Cancel' }).boundingBox();
          expect(verify!.y).toBe(cancel!.y);
          expect(verify!.height).toBe(cancel!.height);
          expect(cancel!.height).toBeLessThanOrEqual(48);
        }
        if (view === 'approvals') {
          await access.getByRole('heading', { name: /^Waiting requests/ }).evaluate(el => el.scrollIntoView({ block: 'center' }));
          await expect(access.getByTestId('device-request')).toBeInViewport();
          await expect(access.getByTestId('device-request').getByRole('button', { name: 'Verify and confirm' })).toBeInViewport();
        }
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
        await page.screenshot({ path: join(pictures, view, `after-${width}-${theme}.png`) });
      }
    }
  };
  await own.getByTestId('session-manager-toggle').click();
  await own.getByRole('button', { name: 'Mark this browser' }).click();
  const panel = own.getByTestId('session-manager-panel');
  await expect(panel.getByTestId('step-up-action')).toContainText('this browser');
  await capture('devices');
  await panel.getByLabel('Authenticator or recovery code').fill('123456');
  await panel.getByRole('button', { name: 'Verify and continue' }).click();
  await expect(page.getByTestId('confirming-device-wait')).toContainText('Confirm this on your confirming device.');
  await capture('waiting');
  await page.getByTestId('confirming-device-wait').getByRole('button', { name: 'Close', exact: true }).last().click();
  await own.getByTestId('session-manager-close').click();
  marked = true;
  await access.getByTestId('access-reload').click();
  const row = access.getByTestId('device-request');
  await expect(row).toContainText('Release reports');
  await row.getByRole('button', { name: 'Confirm request' }).click();
  await capture('approvals');
  await row.getByLabel('Authenticator or recovery code').fill('654321');
  await row.getByRole('button', { name: 'Verify and confirm' }).click();
  await expect(row).toHaveCount(0);
  expect(lastConfirmation).toBe(request.id);
  expect(received).toBe(request.body);
  expect(errors).toEqual([]);
});

test('confirming device views with a browser security key', async ({ page, baseURL }) => {
  const errors: string[] = [];
  page.on('pageerror', failure => errors.push(failure.message));
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('WebAuthn.enable');
  const { authenticatorId } = await cdp.send('WebAuthn.addVirtualAuthenticator', { options: {
    protocol: 'ctap2', transport: 'usb', hasResidentKey: true, hasUserVerification: true,
    isUserVerified: true, automaticPresenceSimulation: true,
  } });
  await stubNetworkedOwner(page, true);
  const challenge = () => ({ challenge: Buffer.from(crypto.getRandomValues(new Uint8Array(32))).toString('base64url'),
    rpId: new URL(page.url()).hostname });
  let registered = false;
  await page.route('**/api/auth/passkeys/register-options', route => json(route, challenge()));
  await page.route('**/api/auth/passkeys/register', route => {
    registered = true;
    return json(route, { recoveryCodes: [] });
  });
  const overview = { devices: [], hasSecurityKey: true, requests: [] };
  const request = { id: 'b'.repeat(32), method: 'POST', path: '/api/auth/api-tokens', query: '',
    action: 'api-token.create', body: JSON.stringify({ name: 'Browser release', role: 'viewer', projects: ['PROJ-001'] }),
    expiresAt: '2026-12-29T14:35:00Z' };
  let releaseKey!: () => void;
  const waitingForKey = new Promise<void>(resolve => { releaseKey = resolve; });
  const purposes: { action: string; confirmationId?: string }[] = [];
  await page.route('**/api/auth/step-up', route => route.fulfill({ status: 204 }));
  await page.route('**/api/auth/passkeys/step-up-options', async route => {
    purposes.push(route.request().postDataJSON().purpose);
    if (purposes.length === 1) await waitingForKey;
    return json(route, challenge());
  });
  await page.route('**/api/auth/confirming-devices', route => json(route, registered ? overview
    : { ...overview, hasSecurityKey: false }));
  await page.route('**/api/auth/confirming-devices/requests', route => json(route, { ...overview, requests: [request] }));
  await page.route('**/api/auth/api-tokens', route => route.fulfill({ status: 204 }));
  // Chromium requires a domain name for the WebAuthn relying party.
  const access = await openAccess(page, baseURL!.replace('127.0.0.1', 'localhost'));
  page.on('console', message => {
    if (message.type() !== 'error') return;
    const url = message.location().url;
    if (url && optionalOperatorRoute(new URL(url)) && message.text().includes('404')) return;
    errors.push(url + ' ' + message.text());
  });
  const capture = async (view: string, focus: Locator) => {
    const evidence = process.env.JOB_RESULTS_DIR ?? resultDir;
    mkdirSync(join(evidence, view), { recursive: true });
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        await focus.evaluate(element => element.scrollIntoView({ block: 'center' }));
        await expect(focus).toBeInViewport();
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
        await page.screenshot({ path: join(evidence, view, `after-${width}-${theme}.png`) });
      }
    }
  };
  await access.getByTestId('session-manager-toggle').click();
  const panel = access.getByTestId('session-manager-panel');
  await panel.getByRole('button', { name: 'Add passkey' }).click();
  const enrollment = panel.getByTestId('enrollment-step-up');
  await enrollment.getByLabel('Authenticator or recovery code').fill('123456');
  const sent = page.waitForRequest('**/api/auth/passkeys/register');
  await enrollment.getByRole('button', { name: 'Verify', exact: true }).click();
  const proof = (await sent).postDataJSON();
  // Studio sends the raw getAuthenticatorData() buffer, base64url encoded.
  const bytes = Buffer.from(proof.authenticatorData, 'base64url');
  const { credentials } = await cdp.send('WebAuthn.getCredentials', { authenticatorId });
  expect(credentials).toHaveLength(1);
  expect(bytes[32] & 0x5d).toBe(0x45);
  const id = bytes.subarray(55, 55 + bytes.readUInt16BE(53));
  expect(id.toString('base64url')).toBe(proof.credentialId);
  expect(id).toEqual(Buffer.from(credentials[0].credentialId, 'base64'));
  await expect(panel.getByTestId('factor-bound-notice')).toBeVisible();
  await panel.getByTestId('session-manager-close').click();
  await access.getByTestId('access-reload').click();
  const unlock = access.getByRole('button', { name: 'View requests with a security key' });
  await expect(unlock).toBeVisible();
  await expect(access.getByText('Browser release', { exact: false })).toHaveCount(0);
  await unlock.click();
  await expect(unlock).toHaveAttribute('aria-busy', 'true');
  await expect(unlock).toBeDisabled();
  await capture('key-pending', unlock);
  releaseKey();
  const row = access.getByTestId('device-request');
  await expect(row).toContainText('Browser release');
  await row.getByRole('button', { name: 'Confirm request' }).click();
  await expect(row.getByLabel('Authenticator or recovery code')).toHaveCount(0);
  const verify = row.getByRole('button', { name: 'Confirm with security key' });
  await expect(verify).toBeVisible();
  await capture('key-requests', row);
  await verify.click();
  await expect(row).toHaveCount(0);
  expect(purposes.map(purpose => purpose.action)).toEqual(['device.requests', request.action]);
  expect(purposes[1].confirmationId).toBe(request.id);
  expect(errors).toEqual([]);
});

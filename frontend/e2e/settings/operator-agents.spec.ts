import { test, expect, type Locator, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { purposeOf } from '../helpers/step-up';
import { setTheme } from '../helpers/theme';

/**
 * SM-1 (AGT-3372): the Owner manages operator agents and reads their audit
 * trail in Settings > Access. SM-2 (AGT-3373): the Owner ends one session,
 * ends all operator access with the kill switch, and runs a drill. Every
 * operator, kill switch, and audit route is mocked so the flow is
 * deterministic; screenshots land in JOB_RESULTS_DIR for review.
 */
const resultDir = process.env.JOB_RESULTS_DIR ?? join('test-results', 'operator-agents');
const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
/** Built at runtime so no credential-shaped literal lands in source. */
const sessionToken = ['oas', 'opa_studio', 'ses_e2e', Math.random().toString(36).slice(2)].join('.');
const created = '2026-11-01T09:00:00Z';

type SessionState = 'active' | 'expired' | 'revoked';

function session(agentId: string, id: string, name: string | null, state: SessionState, createdAt: string, expiresAt: string, lastUsedAt: string | null) {
  return {
    id, operatorAgentId: agentId, name, actor: `operator-agent:${agentId}/session:${id}`, delegatedBy: 'usr_owner',
    createdAt, createdBy: 'usr_owner', expiresAt, renewedAt: null, lastUsedAt,
    revokedAt: state === 'revoked' ? expiresAt : null, state,
  };
}

function entry(sequence: number, agentId: string, sessionId: string, operation: string, target: string | null, outcome: string, at: string) {
  return {
    sequence, at, stream: 'iam', actor: `operator-agent:${agentId}/session:${sessionId}`, session: sessionId, delegatedBy: 'usr_owner',
    operation, target, parameterDigest: `sha256-${sequence.toString(16).padStart(4, '0')}${'5e1f'.repeat(15)}`, outcome,
    hash: `h${sequence}`, previousHash: `h${sequence - 1}`,
  };
}

function operatorState() {
  const agents = [{
    id: 'opa_release', name: 'release-operator', description: 'Checks release candidates' as string | null, createdAt: created, createdBy: 'usr_owner', disabledAt: null as string | null,
    sessions: [
      session('opa_release', 'ses_morning', 'Morning check', 'active', '2026-11-02T07:00:00Z', '2026-11-02T15:00:00Z', '2026-11-02T08:40:00Z'),
      session('opa_release', 'ses_yesterday', null, 'expired', '2026-11-01T09:00:00Z', '2026-11-01T17:00:00Z', '2026-11-01T16:10:00Z'),
    ],
  }];
  const entries = [
    entry(46, 'opa_release', 'ses_morning', 'task.move', 'PROJ-001/AGT-12', 'succeeded', '2026-11-02T08:40:00Z'),
    entry(45, 'opa_release', 'ses_morning', 'task.comment', 'PROJ-001/AGT-12', 'succeeded', '2026-11-02T08:39:12Z'),
    entry(44, 'opa_release', 'ses_morning', 'settings.write', 'workspace/retention', 'denied', '2026-11-02T08:20:41Z'),
    entry(43, 'opa_release', 'ses_yesterday', 'task.read', 'PROJ-002/AGT-7', 'succeeded', '2026-11-01T16:10:00Z'),
    { ...entry(42, 'opa_release', 'ses_yesterday', 'session.start', null, 'succeeded', '2026-11-01T09:00:00Z'), parameterDigest: null },
  ];
  return {
    agents,
    entries,
    backupEntries: backupEntries(),
    integrity: { state: 'verified', checkedAt: '2026-11-02T08:00:00Z', verifiedThrough: 45, message: null as string | null, alert: false },
    forwarding: {
      sinkKind: 'syslog', configured: true, headSequence: 46, forwardedSequence: 44, pending: 2,
      lastForwardedAt: '2026-11-02T08:30:00Z' as string | null, oldestPendingAt: '2026-11-02T08:39:12Z' as string | null,
      lastError: null as string | null, alert: false,
    },
    killSwitch: {
      kills: [] as Record<string, unknown>[],
      drills: [drill('drill_oct', 'scheduled-drill', '2026-11-01T03:00:00Z', 418.4, true, null)] as Record<string, unknown>[],
      nextDrillAt: '2026-12-01T03:00:00Z' as string | null,
      drillIntervalHours: 720,
      operationsServerConfigured: true,
      outOfBandRequestPending: false,
    },
  };
}

/** AGT-3737: backup records of the audit chain, by the scheduler, an operator, the Owner, and the offline restore. */
function backupEntries() {
  const backup = (sequence: number, at: string, actor: string, operation: string, target: string | null, outcome: string, summary: string,
    extra: { session?: string; delegatedBy?: string } = {}) => ({
    sequence, at, actor, session: extra.session ?? null, delegatedBy: extra.delegatedBy ?? null, operation, target, outcome,
    trigger: actor === 'schedule' ? 'schedule' : actor.startsWith('offline:') ? 'offline' : `manual:${actor}`, summary, hash: `b${sequence}`,
  });
  const id = 'studio-backup-20261109T060000Z-a1b2c3';
  return [
    backup(60, '2026-11-10T07:32:00Z', 'usr_owner', 'backup.contents.read', id, 'succeeded', 'Viewed archive content list.'),
    backup(59, '2026-11-10T07:31:00Z', 'usr_owner', 'backup.inventory.read', null, 'succeeded', 'Viewed backup inventory.'),
    backup(58, '2026-11-10T07:30:00Z', 'offline:ops@restore-host', 'backup.restore', `${id}.studio-backup`, 'succeeded',
      `Restored backup ${id}: 412 files, 3 checkouts cloned, skipped sources: none.`),
    backup(57, '2026-11-09T09:02:00Z', 'usr_owner', 'backup.retention', null, 'succeeded',
      'Removed 11 local backups; newest 1 retained (configured 12).'),
    backup(56, '2026-11-09T09:00:00Z', 'usr_operator', 'backup.retention', null, 'denied',
      'Retention down to 1 archive refused: below the configured 12 needs the Owner role.'),
    backup(55, '2026-11-09T08:41:00Z', 'operator-agent:opa_release/session:ses_morning', 'backup.verify', id, 'succeeded',
      `Restore verification of ${id}: Restored 412 files and 3 checkout records into an empty staging host; every hash matched.`,
      { session: 'ses_morning', delegatedBy: 'usr_owner' }),
    backup(54, '2026-11-09T06:00:09Z', 'schedule', 'backup.upload', id, 'failed',
      `Copy of ${id} to the s3 target failed: connection refused`),
    backup(53, '2026-11-09T06:00:04Z', 'schedule', 'backup.create', id, 'succeeded',
      `Created encrypted backup ${id} (412 files, 1048576 bytes).`),
  ];
}

function drill(id: string, trigger: string, startedAt: string, durationMs: number, passed: boolean, failure: string | null) {
  return {
    id, trigger, startedAt, durationMs, studioRefusedMs: passed ? 2.6 : null, operationsServerState: passed ? 'revoked' : 'pending',
    operationsServerMs: passed ? durationMs - 3 : null, otherSessionsKept: true, passed, failure, operatorAgentId: 'opa_drill',
  };
}

function kill(id: string, kind: 'all' | 'session', at: string, agentIds: string[], sessionIds: string[], reason: string | null, operationsState: string,
  ended: { standingGrantIds?: string[]; approvalIds?: string[] } = {}) {
  return {
    id, kind, trigger: 'studio', actor: 'human:usr_owner', reason, at, operatorAgentIds: agentIds, sessionIds,
    standingGrantIds: ended.standingGrantIds ?? [], approvalIds: ended.approvalIds ?? [], allOperators: kind === 'all',
    operationsServer: {
      state: operationsState, attempts: operationsState === 'not-required' ? 0 : 1, lastAttemptAt: at,
      lastError: operationsState === 'pending' ? 'http-503' : null,
      revokedPrincipalIds: operationsState === 'revoked' ? ['release-console'] : [], cancelledOperations: operationsState === 'revoked' ? 1 : 0,
      completedAt: operationsState === 'revoked' ? at : null,
    },
    notifiedAt: at,
  };
}

async function stubNetworkedOwner(page: Page): Promise<ReturnType<typeof operatorState>> {
  const owner = { id: 'usr_owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [], disabled: false, mustChangePassword: false };
  const status = { profile: 'networked', bootstrapRequired: false, authenticated: true, user: owner };
  await page.route('**/hubs/v1/studio/negotiate?*', route => json(route, {
    negotiateVersion: 1, connectionId: 'operator-e2e', connectionToken: 'operator-e2e',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio*', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/auth/status', route => json(route, status));
  await page.route('**/api/auth/sessions', route => json(route, []));
  await page.route('**/api/auth/confirming-devices', route => json(route, { devices: [], hasSecurityKey: true, requests: [] }));
  await page.route('**/api/magazine/owner-notifications', route => json(route, { notices: [] }));
  await page.route('**/api/v1/studio/auth/status', route => json(route, status));
  await page.route('**/api/projects', route => route.request().method() === 'GET'
    ? json(route, [{ id: 'PROJ-001', displayName: 'Website', shortCode: 'WEB', workspaceId: 'ws_main', storageLocation: '/w/website', sortOrder: 0 }])
    : route.continue());
  await page.route('**/api/auth/iam/operator-batches', route => json(route, []));
  await page.route('**/api/auth/iam/session-limits', route => json(route, {
    defaultLifetimeHours: 168, ownerLifetimeHours: null, adminLifetimeHours: 168, idleHours: 24,
  }));
  await page.route('**/api/auth/iam', route => json(route, {
    roles: [{ id: 'owner', displayName: 'Owner', description: 'Break-glass role.', permissions: [], bindableScopes: ['workspace'], serviceAccountBindable: false }],
    permissions: [], iamVersion: 1, groups: [], invitations: [],
    users: [owner],
    serviceAccounts: [
      { id: 'sa_deploy', name: 'deploy-bot', description: 'Stage deploys', createdAt: created, tokens: [] },
      // The account behind an operator agent: the service-account panel must not list it.
      { id: 'sa_opa_release', name: 'release-operator', createdAt: created, origin: 'operator-agent', createdBy: 'usr_owner', tokens: [] },
    ],
    bindings: [{ id: 'rb_owner', principalKind: 'user', principalId: 'usr_owner', role: 'owner', scope: { kind: 'workspace' }, source: 'bootstrap', createdAt: created }],
  }));
  await page.route('**/api/auth/runner-enrollments', route => json(route, []));
  await page.route('**/api/auth/runner-enrollment-requests', route => json(route, []));
  await page.route('**/api/auth/runners', route => json(route, []));
  await page.route(url => url.pathname === '/api/auth/audit/factors', route => json(route, []));
  await stubGrantRoutes(page);
  await page.route(url => url.pathname.startsWith('/api/auth/iam/operator-approvals'), route => json(route, []));
  await page.route(url => url.pathname === '/api/auth/iam/operator-confirmation-levels', route => json(route, []));
  await page.route(url => url.pathname.startsWith('/api/auth/iam/break-glass'), route => json(route, []));
  return stubOperatorRoutes(page, operatorState());
}

async function stubOperatorRoutes(page: Page, state: ReturnType<typeof operatorState>) {
  await page.route(url => url.pathname.startsWith('/api/auth/iam/operator-agents'), async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.split('/').slice(5);
    if (request.method() === 'GET' && path.length === 0) return json(route, state.agents);
    if (request.method() === 'POST' && path.length === 0) {
      const body = request.postDataJSON() as { name: string; description?: string };
      const agent = { id: 'opa_studio', name: body.name, description: body.description ?? null, createdAt: '2026-11-02T09:00:00Z', createdBy: 'usr_owner', disabledAt: null, sessions: [] as ReturnType<typeof session>[] };
      state.agents.push(agent);
      return json(route, agent);
    }
    if (request.method() === 'POST' && path[1] === 'sessions' && path.length === 2) {
      const body = request.postDataJSON() as { name?: string; lifetimeHours?: number };
      const agent = state.agents.find(candidate => candidate.id === path[0])!;
      const expiresAt = new Date(Date.parse('2026-11-02T09:05:00Z') + (body.lifetimeHours ?? 8) * 3_600_000).toISOString();
      agent.sessions.push(session(agent.id, 'ses_e2e', body.name ?? null, 'active', '2026-11-02T09:05:00Z', expiresAt, null));
      state.entries.unshift(entry(47, agent.id, 'ses_e2e', 'session.start', null, 'succeeded', '2026-11-02T09:05:00Z'));
      state.forwarding = { ...state.forwarding, headSequence: 47, pending: 3 };
      return json(route, {
        operatorAgentId: agent.id, sessionId: 'ses_e2e', token: sessionToken,
        actor: `operator-agent:${agent.id}/session:ses_e2e`, delegatedBy: 'usr_owner', expiresAt,
      });
    }
    if (request.method() === 'POST' && path[1] === 'sessions' && path[3] === 'kill') {
      const agent = state.agents.find(candidate => candidate.id === path[0])!;
      agent.sessions = agent.sessions.map(item => item.id === path[2] ? { ...item, state: 'revoked' as SessionState, revokedAt: '2026-11-02T09:10:00Z' } : item);
      const record = kill('kill_session', 'session', '2026-11-02T09:10:00Z', [agent.id], [path[2]], null, 'not-required',
        { approvalIds: ['apr_morning'] });
      state.killSwitch.kills.unshift(record);
      return json(route, record);
    }
    return json(route, { message: 'Unexpected operator route in the e2e stub.' }, 400);
  });
  await page.route(url => url.pathname.startsWith('/api/auth/iam/operator-kill-switch'), route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (request.method() === 'GET') return json(route, state.killSwitch);
    if (path.endsWith('/end-all')) {
      const body = request.postDataJSON() as { reason?: string };
      const live = state.agents.flatMap(agent => agent.sessions.filter(item => item.state === 'active').map(item => item.id));
      state.agents = state.agents.map(agent => ({
        ...agent, disabledAt: '2026-11-02T09:12:00Z',
        sessions: agent.sessions.map(item => item.state === 'active' ? { ...item, state: 'revoked' as SessionState, revokedAt: '2026-11-02T09:12:00Z' } : item),
      }));
      const record = kill('kill_all', 'all', '2026-11-02T09:12:00Z', state.agents.map(agent => agent.id), live, body.reason ?? null, 'revoked',
        { standingGrantIds: ['grant_release'], approvalIds: ['apr_release'] });
      state.killSwitch.kills.unshift(record);
      return json(route, record);
    }
    if (path.endsWith('/drills')) {
      const result = drill('drill_manual', 'manual-drill', '2026-11-02T09:14:00Z', 236.9, true, null);
      state.killSwitch.drills.unshift(result);
      return json(route, result);
    }
    return json(route, { message: 'Unexpected kill switch route in the e2e stub.' }, 400);
  });
  await page.route(url => url.pathname === '/api/auth/audit/operator-activity', route => {
    const sessionId = new URL(route.request().url()).searchParams.get('sessionId');
    return json(route, {
      operatorAgents: state.agents,
      entries: sessionId ? state.entries.filter(item => item.session === sessionId) : state.entries,
      integrity: state.integrity,
      forwarding: state.forwarding,
    });
  });
  await page.route(url => url.pathname === '/api/auth/audit/backups', route => json(route, { entries: state.backupEntries, integrity: state.integrity }));
  await page.route(url => url.pathname === '/api/auth/audit/verify', route => {
    state.integrity = { ...state.integrity, state: 'verified', checkedAt: '2026-11-02T09:06:00Z', verifiedThrough: state.entries[0].sequence };
    return json(route, state.integrity);
  });
  return state;
}

async function openAccess(page: Page) {
  await page.goto('/#/workspace/settings/access', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  await expect(page.getByTestId('workspace-access-overlay')).toBeVisible({ timeout: 30_000 });
  const access = page.getByTestId('access-area');
  await expect(access.getByRole('heading', { name: /^People/ })).toBeVisible();
  return access;
}

async function shoot(page: Page, target: string | Locator, name: string) {
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    const section = typeof target === 'string' ? page.locator(target) : target;
    await section.scrollIntoViewIfNeeded();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await section.screenshot({ path: join(resultDir, `${name}-${theme}.png`) });
  }
}

/** The section at desktop width, and its open second-factor dialog at phone width, where nothing may overflow. */
async function shootDialog(page: Page, selector: string, name: string) {
  await shoot(page, selector, name);
  const desktop = page.viewportSize()!;
  await page.setViewportSize({ width: 390, height: 1200 });
  const dialog = page.locator(selector).locator('app-owner-step-up').filter({ hasText: 'You confirm' });
  await expect(dialog).toBeVisible();
  const box = (await dialog.boundingBox())!;
  expect(box.x).toBeGreaterThanOrEqual(0);
  expect(box.x + box.width).toBeLessThanOrEqual(390);
  expect(await dialog.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
  await shoot(page, dialog, `${name}-390`);
  await page.setViewportSize(desktop);
}

test('owner creates an operator agent, starts a session once, and reads the audited activity', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1400 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);

  const operators = access.getByTestId('access-operator-agents');
  await expect(access.getByRole('heading', { name: 'Operator agents' })).toBeVisible();
  await expect(operators.getByTestId('access-operator-session-ses_morning')).toContainText('operator-agent:opa_release/session:ses_morning');
  await expect(operators.getByTestId('access-operator-session-ses_morning')).toContainText('Active');
  await expect(operators.getByTestId('access-operator-session-ses_yesterday')).toContainText('Expired');
  await expect(access.getByTestId('access-service-accounts')).toContainText('deploy-bot');
  await expect(access.getByTestId('access-service-accounts')).not.toContainText('release-operator');

  await operators.getByTestId('access-operator-agent-name').fill('studio-operator');
  await operators.getByTestId('access-operator-agent-description').fill('Runs studio checks for the Owner');
  await operators.getByTestId('access-operator-agent-create').click();
  await expect(operators.getByTestId('access-operator-agent-opa_studio')).toContainText('studio-operator');

  await operators.getByTestId('access-operator-session-name-opa_studio').fill('Evening check');
  await expect(operators.getByTestId('access-operator-session-lifetime-opa_studio')).toHaveValue('8');
  await operators.getByTestId('access-operator-session-lifetime-opa_studio').selectOption('4');
  await operators.getByTestId('access-operator-session-start-opa_studio').click();
  const issued = operators.getByTestId('access-operator-session-issued');
  await expect(issued.getByTestId('access-operator-session-token')).toHaveText(sessionToken);
  await expect(issued).toContainText('only the Owner can renew it');
  await expect(operators.getByTestId('access-operator-session-ses_e2e')).toContainText('operator-agent:opa_studio/session:ses_e2e');
  await shoot(page, 'section[aria-labelledby="access-operators-title"]', 'operator-agents');

  await issued.getByTestId('access-operator-session-done').click();
  await expect(operators.getByTestId('access-operator-session-issued')).toHaveCount(0);
  await expect(access).not.toContainText(sessionToken);

  const activity = access.getByTestId('access-operator-activity');
  await expect(activity.getByTestId('access-audit-entry-47')).toContainText('session.start');
  await expect(activity.getByTestId('access-audit-entry-46')).toContainText('sha256-002e5');
  await expect(activity.getByTestId('access-audit-integrity')).toContainText('Chain verified through entry 45');
  await expect(activity.getByTestId('access-audit-integrity')).not.toHaveAttribute('data-tone', 'alert');
  await expect(activity.getByTestId('access-audit-forwarding')).toContainText('Forwarded 44 of 47 to syslog');
  await expect(activity.getByTestId('access-audit-forwarding')).toContainText('3 pending');
  await activity.getByTestId('access-audit-verify').click();
  await expect(activity.getByTestId('access-audit-integrity')).toContainText('Chain verified through entry 47');

  await activity.getByTestId('access-activity-session-ses_morning').click();
  await expect(activity.getByTestId('access-activity-session-ses_morning')).toHaveAttribute('aria-current', 'true');
  await expect(activity.getByTestId('access-audit-entry-43')).toHaveCount(0);
  await expect(activity.getByTestId('access-audit-entry-44')).toContainText('denied');
  await activity.getByTestId('access-activity-session-all').click();
  await expect(activity.getByTestId('access-audit-entry-43')).toBeVisible();
  await shoot(page, 'section[aria-labelledby="access-operator-activity-title"]', 'operator-activity');
});

test('owner reads who created, copied, verified, pruned, and restored backups, with each outcome', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1400 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);

  await expect(access.getByRole('heading', { name: 'Backup activity' })).toBeVisible();
  const backups = access.getByTestId('access-backup-activity');
  await expect(backups.getByTestId('access-backup-activity-caption')).toContainText('Newest 8 records');
  await expect(backups.getByTestId('access-backup-entry-59')).toContainText('View backup inventory');
  await expect(backups.getByTestId('access-backup-entry-60')).toContainText('View archive contents');
  await expect(backups.getByTestId('access-backup-entry-53')).toContainText('Create');
  await expect(backups.getByTestId('access-backup-entry-53')).toContainText('schedule');
  await expect(backups.getByTestId('access-backup-outcome-54')).toHaveAttribute('data-tone', 'danger');
  await expect(backups.getByTestId('access-backup-entry-55')).toContainText('for usr_owner');
  await expect(backups.getByTestId('access-backup-entry-56')).toContainText('Refused');
  await expect(backups.getByTestId('access-backup-outcome-56')).toHaveAttribute('data-tone', 'warning');
  await expect(backups.getByTestId('access-backup-entry-57')).toContainText('usr_owner');
  await expect(backups.getByTestId('access-backup-entry-58')).toContainText('Offline restore');
  await expect(backups.getByTestId('access-backup-entry-58')).toContainText('offline:ops@restore-host');
  await shoot(page, 'section[aria-labelledby="access-backup-activity-title"]', 'backup-activity');

  await page.setViewportSize({ width: 390, height: 1200 });
  const section = page.locator('section[aria-labelledby="access-backup-activity-title"]');
  await section.scrollIntoViewIfNeeded();
  // The table scrolls inside its own frame; the page itself does not widen.
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true);
  await shoot(page, 'section[aria-labelledby="access-backup-activity-title"]', 'backup-activity-390');
});

test('backup activity stays hidden when the server refuses the read', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1100 });
  await stubNetworkedOwner(page);
  await page.route(url => url.pathname === '/api/auth/audit/backups', route => json(route, { error: 'forbidden' }, 403));
  const access = await openAccess(page);
  await expect(access.getByRole('heading', { name: /^Runners/ })).toBeVisible();
  await expect(access.getByTestId('access-backup-activity')).toHaveCount(0);
});

test('the activity status strip turns acute only for a server alert', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1100 });
  const state = await stubNetworkedOwner(page);
  state.integrity = { state: 'failed', checkedAt: '2026-11-02T08:00:00Z', verifiedThrough: 43, message: 'Hash mismatch at entry 44.', alert: true };
  state.forwarding = { ...state.forwarding, configured: false, sinkKind: 'none', forwardedSequence: 0, pending: 46, lastForwardedAt: null, oldestPendingAt: null, alert: false };
  const access = await openAccess(page);

  const activity = access.getByTestId('access-operator-activity');
  await expect(activity.getByTestId('access-audit-integrity')).toHaveAttribute('data-tone', 'alert');
  await expect(activity.getByTestId('access-audit-integrity')).toContainText('Hash mismatch at entry 44.');
  await expect(activity.getByTestId('access-audit-forwarding')).toContainText('No off-host sink configured');
  await expect(activity.getByTestId('access-audit-forwarding')).not.toHaveAttribute('data-tone', 'alert');
  await shoot(page, '[data-testid="access-audit-status"]', 'operator-activity-alert');
});

test('owner ends one session, then all operator access, and runs a drill', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1400 });
  await stubNetworkedOwner(page);
  const access = await openAccess(page);
  const operators = access.getByTestId('access-operator-agents');
  const killSwitch = access.getByTestId('access-operator-kill-switch');

  await expect(access.getByRole('heading', { name: 'Kill switch' })).toBeVisible();
  await expect(killSwitch.getByTestId('access-kill-last')).toContainText('Never used');
  await expect(killSwitch.getByTestId('access-kill-drill')).toHaveAttribute('data-state', 'passed');
  await expect(killSwitch.getByTestId('access-kill-drill-result')).toContainText('Drill passed in 418 ms');
  await expect(killSwitch.getByTestId('access-kill-next-drill')).toContainText('Next scheduled drill');

  // Per-session kill: only the runaway session ends.
  await operators.getByTestId('access-operator-session-kill-ses_morning').click();
  await expect(page.getByTestId('confirm-dialog-detail')).toContainText('release-operator: Morning check');
  await page.getByTestId('confirm-dialog-confirm').click();
  await expect(operators.getByTestId('access-operator-session-ses_morning')).toHaveAttribute('data-state', 'revoked');
  await expect(operators.getByTestId('access-operator-agent-opa_release')).not.toContainText('Disabled');
  await expect(killSwitch.getByTestId('access-kill-kill_session')).toContainText('1 session, 1 approval request');

  // Every operator agent is disabled by the switch.
  await killSwitch.getByTestId('access-kill-reason').fill('Unexpected restarts overnight');
  await killSwitch.getByTestId('access-kill-end-all').click();
  await expect(page.getByTestId('confirm-dialog-detail')).toContainText('Unexpected restarts overnight');
  await page.getByTestId('confirm-dialog-confirm').click();
  await expect(operators.getByTestId('access-operator-agent-opa_release')).toContainText('Disabled');
  await expect(killSwitch.getByTestId('access-kill-last')).toContainText('All operator access, Studio, 1 agent');
  await expect(killSwitch.getByTestId('access-kill-last')).toContainText('1 standing grant, 1 approval request');
  await expect(killSwitch.getByTestId('access-kill-last-operations')).toContainText('Operations Server principals revoked');
  await expect(killSwitch.getByTestId('access-kill-last')).not.toHaveAttribute('data-tone', 'alert');
  await expect(killSwitch.getByTestId('access-kill-reason')).toHaveValue('');

  await killSwitch.getByTestId('access-kill-run-drill').click();
  await expect(killSwitch.getByTestId('access-kill-drill-result')).toContainText('Drill passed in 237 ms');
  await expect(killSwitch.getByTestId('access-kill-drill')).toContainText('Manual drill');
  await shoot(page, 'section[aria-labelledby="access-kill-switch-title"]', 'operator-kill-switch');
});

test('the kill switch turns acute only for a pending revocation, a pending host command, or a failed drill', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1100 });
  const state = await stubNetworkedOwner(page);
  state.killSwitch = {
    ...state.killSwitch,
    kills: [kill('kill_oob', 'all', '2026-11-02T09:20:00Z', ['opa_release'], ['ses_morning'], 'Studio unreachable', 'pending')],
    drills: [drill('drill_failed', 'scheduled-drill', '2026-11-02T03:00:00Z', 10_412.5, false, 'operations-server-unreachable')],
    outOfBandRequestPending: true,
  };
  state.killSwitch.kills[0] = { ...state.killSwitch.kills[0], trigger: 'out-of-band', actor: 'system:control-plane-host' };
  const access = await openAccess(page);
  const killSwitch = access.getByTestId('access-operator-kill-switch');

  await expect(killSwitch.getByTestId('access-kill-pending')).toContainText('A host command is ending all operator access.');
  await expect(killSwitch.getByTestId('access-kill-last')).toHaveAttribute('data-tone', 'alert');
  await expect(killSwitch.getByTestId('access-kill-last')).toContainText('Host command');
  await expect(killSwitch.getByTestId('access-kill-last-operations')).toContainText('Operations Server revocation pending (http-503)');
  await expect(killSwitch.getByTestId('access-kill-drill')).toHaveAttribute('role', 'alert');
  await expect(killSwitch.getByTestId('access-kill-drill-result')).toContainText('Drill failed: operations-server-unreachable');
  await expect(killSwitch.getByTestId('access-kill-kill_oob')).toContainText('Control plane host');
  await shoot(page, 'section[aria-labelledby="access-kill-switch-title"]', 'operator-kill-switch-alert');
});

/** SM-4 (AGT-3375): the operation catalogue and the Owner's standing grants, with a step-up per issue or renewal. */
function grantState() {
  const grant = (id: string, overrides: Record<string, unknown> = {}) => ({
    id, principalId: 'opa_release', principalName: 'release-operator', tier: 'T1', operations: ['card.requeue', 'card.steer'],
    scope: { kind: 'project', project: 'PROJ-001' }, ratePerHour: 6, window: null as { startUtc: string; endUtc: string } | null,
    issuedBy: 'usr_owner', issuedAt: '2026-11-01T09:00:00Z', expiresAt: '2026-11-08T09:00:00Z', renewedAt: null as string | null,
    renewedBy: null as string | null, revokedAt: null as string | null, revokedBy: null as string | null,
    reason: 'Requeue stalled cards', revokeReason: null as string | null, state: 'active', usesLastHour: 2, ...overrides,
  });
  return {
    grant,
    grants: [
      grant('sgr_live'),
      grant('sgr_old', {
        operations: ['service.restart'], scope: { kind: 'host', project: null, host: 'build-host' }, ratePerHour: 2,
        issuedAt: '2026-10-20T09:00:00Z', expiresAt: '2026-10-27T09:00:00Z', state: 'expired', usesLastHour: 0,
        reason: 'Restart the indexer during the migration',
      }),
    ],
    created: [] as Record<string, unknown>[],
    stepUps: [] as unknown[],
    renewed: [] as { id: string; days: number }[],
  };
}

const catalogue = {
  operations: [
    { id: 'observe', tier: 'T0', scopeKind: 'workspace', title: 'Read board, cards, runs, logs, metrics, host status, audit and credential metadata' },
    { id: 'host.inspect', tier: 'T0', scopeKind: 'host', title: 'Inspect a host' },
    { id: 'card.requeue', tier: 'T1', scopeKind: 'project', title: 'Requeue a card' },
    { id: 'card.steer', tier: 'T1', scopeKind: 'project', title: "Steer a card's run" },
    { id: 'service.restart', tier: 'T1', scopeKind: 'host', title: 'Restart an allowlisted service' },
    { id: 'host.drain', tier: 'T1', scopeKind: 'host', title: 'Drain a host' },
    { id: 'gate.rerun', tier: 'T1', scopeKind: 'project', title: 'Re-run a gate' },
    { id: 'stage.deploy', tier: 'T1', scopeKind: 'environment', title: 'Deploy a gate-verified commit to stage' },
    { id: 'production.promote', tier: 'T1', scopeKind: 'environment', title: 'Promote a commit with full gate evidence' },
    { id: 'secrets.change', tier: 'T2', scopeKind: 'project', title: 'Change secrets' },
    { id: 'gate.bypass', tier: 'T2', scopeKind: 'project', title: 'Bypass a gate' },
    { id: 'access.change', tier: 'T2', scopeKind: 'workspace', title: 'Change access' },
    { id: 'grant.change', tier: 'T2', scopeKind: 'workspace', title: 'Change standing grants' },
  ],
  defaultGrantDays: 7, maxGrantDays: 30, defaultRatePerHour: 10, maxRatePerHour: 120,
};

async function stubGrantRoutes(page: Page) {
  const state = grantState();
  await page.route(url => url.pathname === '/api/auth/iam/operator-catalogue', route => json(route, catalogue));
  await page.route(url => url.pathname === '/api/auth/step-up', route => {
    state.stepUps.push(route.request().postDataJSON());
    return json(route, {});
  });
  await page.route(url => url.pathname.startsWith('/api/auth/iam/standing-grants'), route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.split('/').slice(5);
    if (request.method() === 'GET') return json(route, state.grants);
    if (path.length === 0) {
      const body = request.postDataJSON() as Record<string, unknown>;
      state.created.push(body);
      const created = state.grant('sgr_new', {
        operations: body['operations'], scope: body['scope'], ratePerHour: body['ratePerHour'], window: body['window'],
        reason: body['reason'], issuedAt: '2026-11-02T09:10:00Z', expiresAt: '2026-11-16T09:10:00Z', usesLastHour: 0,
      });
      state.grants.unshift(created);
      return json(route, created);
    }
    const target = state.grants.find(candidate => candidate.id === path[0])!;
    if (path[1] === 'renew') {
      const days = (request.postDataJSON() as { expiresInDays: number }).expiresInDays;
      state.renewed.push({ id: target.id, days });
      Object.assign(target, { renewedAt: '2026-11-02T09:12:00Z', expiresAt: '2026-11-09T09:12:00Z' });
      return json(route, target);
    }
    Object.assign(target, { state: 'revoked', revokedAt: '2026-11-02T09:15:00Z', revokedBy: 'usr_owner' });
    return json(route, target);
  });
  return state;
}

test('owner issues, renews, and revokes a standing grant with a fresh second factor', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1600 });
  await stubNetworkedOwner(page);
  const grants = await stubGrantRoutes(page);
  const access = await openAccess(page);
  /** Built at runtime: a one-time code is never a source literal. */
  const code = String(100_000 + Math.floor(Math.random() * 899_999));

  const section = access.getByTestId('access-standing-grants');
  await expect(access.getByRole('heading', { name: 'Standing grants' })).toBeVisible();
  await expect(section.getByTestId('access-catalogue-T0')).toContainText('Inspect a host');
  await expect(section.getByTestId('access-catalogue-T1')).toContainText('Requeue a card');
  await expect(section.getByTestId('access-catalogue-T2')).toContainText('Change standing grants');
  await expect(section.getByTestId('access-grant-operation-secrets.change')).toHaveCount(0);
  await expect(section.getByTestId('access-grant-sgr_live')).toContainText('2 / 6 per hour');
  await expect(section.getByTestId('access-grant-sgr_old')).toContainText('Expired');
  await expect(section.getByTestId('access-grant-renew-sgr_old')).toHaveCount(0);

  await section.getByTestId('access-grant-operation-card.requeue').check();
  await section.getByTestId('access-grant-operation-service.restart').check();
  await section.getByTestId('access-grant-project').fill('PROJ-001');
  await expect(section.getByTestId('access-grant-uncovered')).toContainText('Restart an allowlisted service');
  await expect(section.getByTestId('access-grant-issue')).toBeDisabled();
  await section.getByTestId('access-grant-operation-service.restart').uncheck();
  await section.getByTestId('access-grant-rate').fill('4');
  await section.getByTestId('access-grant-window-start').fill('22:00');
  await section.getByTestId('access-grant-window-end').fill('06:00');
  await section.getByTestId('access-grant-lifetime').selectOption('14');
  await section.getByTestId('access-grant-reason').fill('Requeue stalled cards overnight');
  await expect(section.getByTestId('step-up-action')).toHaveText('You confirm: allow release-operator Requeue a card in Project PROJ-001 for 14 days.');
  await section.getByTestId('access-grant-code').fill(code);
  await section.getByRole('button', { name: 'Verify code', exact: true }).click();
  await expect(section.getByText('Verification completed.', { exact: true })).toBeVisible();
  await section.getByTestId('access-grant-issue').click();

  const issued = section.getByTestId('access-grant-sgr_new');
  await expect(issued).toContainText('22:00 to 06:00 UTC');
  await expect(issued).toContainText('0 / 4 per hour');
  expect(grants.stepUps).toEqual([{ code, purpose: purposeOf('standing-grant.issue', '/api/auth/iam/standing-grants', grants.created[0]) }]);
  expect(grants.created).toEqual([{
    principalId: 'opa_release', operations: ['card.requeue'], scope: { kind: 'project', project: 'PROJ-001' },
    ratePerHour: 4, window: { startUtc: '22:00', endUtc: '06:00' }, expiresInDays: 14, reason: 'Requeue stalled cards overnight',
  }]);
  await expect(section.getByTestId('access-grant-code')).toHaveValue('');
  await shoot(page, 'section[aria-labelledby="access-grants-title"]', 'standing-grants');

  await section.getByTestId('access-grant-renew-sgr_live').click();
  const renewal = section.getByTestId('access-grant-renewal');
  await expect(renewal.getByTestId('step-up-action')).toContainText('You confirm: renew the grant of release-operator');
  await shootDialog(page, 'section[aria-labelledby="access-grants-title"]', 'standing-grant-renewal');
  await renewal.getByTestId('access-grant-renew-code').fill(code);
  await renewal.getByRole('button', { name: 'Verify and renew' }).click();
  await expect.poll(() => grants.renewed).toEqual([{ id: 'sgr_live', days: 14 }]);
  expect(grants.stepUps).toHaveLength(2);

  await section.getByTestId('access-grant-revoke-sgr_new').click();
  await expect(page.getByTestId('confirm-dialog-detail')).toContainText('release-operator: Requeue a card');
  await page.getByTestId('confirm-dialog-confirm').click();
  await expect(issued).toHaveAttribute('data-state', 'revoked');
  await expect(section.getByTestId('access-grant-revoke-sgr_new')).toHaveCount(0);
  expect(grants.stepUps).toHaveLength(2);
});

/** SM-5 (AGT-3376): the Owner approves or rejects a T2 operator request after a step-up; the actor comes from the session. */
function approvalState() {
  const approval = (id: string, overrides: Record<string, unknown> = {}) => ({
    id, principalId: 'opa_release', principalName: 'release-operator', sessionId: 'ses_morning',
    actor: 'operator-agent:opa_release/session:ses_morning', delegatedBy: 'human:usr_owner',
    operation: 'data.delete', operationTitle: 'Delete data', tier: 'T2', method: 'DELETE', path: '/api/tasks/AGT-12',
    query: '?project=PROJ-001', parameters: null as string | null, parameterDigest: `sha256:${'4c1d9e07'.repeat(8)}`,
    target: 'project:PROJ-001/task:AGT-12', instructionSource: 'owner-chat', reason: 'Remove the duplicate card' as string | null,
    requestedAt: '2026-11-04T09:00:00Z', expiresAt: '2026-11-04T09:15:00Z', state: 'pending',
    decidedBy: null as string | null, decidedAt: null as string | null, decisionNote: null as string | null,
    approvalExpiresAt: null as string | null, usedAt: null as string | null, resultStatus: null as number | null,
    cancelledAt: null as string | null, cancelReason: null as string | null,
    explanation: { sentence: 'Delete card AGT-12', effect: 'The card and its files are gone from Studio.', undo: 'Can be undone: no.',
      contentNotice: null as string | null },
    ...overrides,
  });
  return {
    approvals: [
      approval('apr_wait'),
      approval('apr_web', {
        operation: 'secrets.change', operationTitle: 'Change secrets', method: 'POST', path: '/api/projects/PROJ-001/secrets', query: '',
        parameters: '{\n  "name": "DEPLOY_VALUE",\n  "value": "[masked]",\n  "environment": "stage"\n}',
        parameterDigest: `sha256:${'9b2e61af'.repeat(8)}`, instructionSource: 'web-page', reason: null,
        requestedAt: '2026-11-04T09:04:00Z', expiresAt: '2026-11-04T09:19:00Z', target: 'project:PROJ-001',
        explanation: { sentence: 'Save secret DEPLOY_VALUE for project PROJ-001',
          effect: 'Programs that use this name get the new value. The value is not shown to you.',
          undo: 'Can be undone: no, the earlier value must be entered again.', contentNotice: 'Values that look like secrets are hidden.' },
      }),
      approval('apr_done', {
        operation: 'gate.bypass', operationTitle: 'Bypass a gate', method: 'POST', path: '/api/tasks/AGT-9/external-completion', query: '',
        requestedAt: '2026-11-04T08:20:00Z', expiresAt: '2026-11-04T08:35:00Z', state: 'used', decidedBy: 'usr_owner',
        decidedAt: '2026-11-04T08:22:00Z', approvalExpiresAt: '2026-11-04T08:37:00Z', usedAt: '2026-11-04T08:23:00Z', resultStatus: 200,
        instructionSource: 'card', target: 'project:PROJ-001/task:AGT-9',
      }),
    ],
    decisions: [] as { id: string; decision: string; body: unknown }[],
    stepUps: [] as unknown[],
  };
}

async function stubApprovalRoutes(page: Page) {
  const state = approvalState();
  await page.route(url => url.pathname === '/api/auth/step-up', route => {
    state.stepUps.push(route.request().postDataJSON());
    return json(route, {});
  });
  await page.route(url => url.pathname.startsWith('/api/auth/iam/operator-approvals'), route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.split('/').slice(5);
    if (request.method() === 'GET') return json(route, state.approvals);
    const target = state.approvals.find(candidate => candidate.id === path[0])!;
    const approve = path[1] === 'approve';
    state.decisions.push({ id: target.id, decision: path[1], body: request.postDataJSON() });
    // The stub, like the server, records the session's Owner; nothing in the request names the actor.
    Object.assign(target, {
      state: approve ? 'approved' : 'rejected', decidedBy: 'usr_owner', decidedAt: '2026-11-04T09:06:00Z',
      decisionNote: (request.postDataJSON() as { note?: string }).note ?? null, approvalExpiresAt: approve ? '2026-11-04T09:21:00Z' : null,
    });
    return json(route, target);
  });
  return state;
}

for (const refreshed of ['pending', 'read failed', 'read denied', 'expired', 'rejected'] as const) {
  test(`owner sees a refused T2 decision when the refresh returns ${refreshed}`, async ({ page }) => {
    test.setTimeout(90_000);
    await page.setViewportSize({ width: 1440, height: 1200 });
    await stubNetworkedOwner(page);
    const { approvals } = approvalState();
    const target = approvals[0];
    const reason = 'Owner confirmation expired before the decision was recorded.';
    const code = String(100_000 + Math.floor(Math.random() * 899_999));
    const note = 'Duplicate confirmed';
    let listReads = 0;
    let decisions = 0;
    let stepUps = 0;
    let releaseDecision!: () => void;
    const holdDecision = new Promise<void>(resolve => { releaseDecision = resolve; });
    await page.route('**/api/auth/step-up', route => {
      stepUps++;
      expect(route.request().postDataJSON()).toEqual({ code,
        purpose: purposeOf('operator-approval.decide', '/api/auth/iam/operator-approvals/apr_wait/approve', { note }) });
      return json(route, {});
    });
    await page.route('**/api/auth/iam/operator-approvals', route => {
      listReads++;
      if (listReads === 2) {
        if (refreshed === 'read failed') return json(route, { message: 'The approval list is temporarily unavailable.' }, 503);
        if (refreshed === 'read denied') return json(route, { message: 'Access to the approval list was refused.' }, 403);
        target.state = refreshed;
      }
      return json(route, approvals);
    });
    await page.route('**/api/auth/iam/operator-approvals/*/approve', async route => {
      decisions++;
      expect(route.request().postDataJSON()).toEqual({ note });
      await holdDecision;
      return json(route, { message: reason }, 409);
    });

    await page.goto('/#/workspace/settings/access', { waitUntil: 'domcontentloaded', timeout: 30_000 });
    const section = page.getByTestId('access-area').getByTestId('access-operator-approvals');
    const row = section.getByTestId('access-approval-apr_wait');
    const approve = row.getByTestId('access-approval-approve-apr_wait');
    const reject = row.getByTestId('access-approval-reject-apr_wait');
    const draft = row.getByTestId('access-approval-note-apr_wait');
    const factor = section.getByTestId('access-approval-code');
    await expect(draft).toBeVisible({ timeout: 30_000 });
    await draft.fill(note);
    await approve.click();
    await expect(section.getByTestId('step-up-action')).toContainText('You confirm: approve Delete data');
    await factor.fill(code);
    await section.getByRole('button', { name: 'Verify code', exact: true }).click();
    try {
      await expect(approve).toHaveAttribute('aria-busy', 'true');
      await expect(approve).toHaveAttribute('data-pending-label', 'Confirming…');
      await expect(approve).toBeDisabled();
      await expect(reject).toBeDisabled();
      await expect(section.getByTestId('access-approval-approve-apr_web')).not.toHaveAttribute('aria-busy', 'true');
      await expect(draft).toHaveValue(note);
    } finally {
      releaseDecision();
    }

    if (refreshed === 'read failed' || refreshed === 'read denied') {
      const readError = section.getByTestId('access-approval-error');
      await expect(readError).toContainText(refreshed === 'read failed'
        ? 'The approval list is temporarily unavailable.' : 'Access to the approval list was refused.');
      await expect(readError).not.toContainText(reason);
      if (refreshed === 'read failed') {
        await expect(row.getByRole('alert')).toContainText(reason);
        await expect(row).toContainText('Refresh approval requests to check the current state');
        await expect(approve).toBeDisabled();
        await expect(reject).toBeDisabled();
        await expect(draft).toHaveValue(note);
      } else {
        await expect(row).toHaveCount(0);
        await expect(section).toContainText(reason);
      }
      await section.getByRole('button', { name: 'Refresh approval requests' }).click();
      await expect(readError).toHaveCount(0);
      expect(listReads).toBe(3);
    }

    if (refreshed === 'expired' || refreshed === 'rejected') {
      await expect(row).toHaveAttribute('data-state', refreshed);
      await expect(row).toContainText(reason);
      await expect(row).toContainText(note);
      await expect(approve).toHaveCount(0);
      await expect(reject).toHaveCount(0);
      if (refreshed === 'expired') await expect(row).toContainText('Ask the operator for a new request.');
    } else {
      await expect(row.getByRole('alert')).toContainText(reason);
      await expect(row).toContainText('You can confirm again with a fresh second factor.');
      await expect(draft).toHaveValue(note);
      await expect(reject).toBeEnabled();
      await expect(approve).toBeEnabled();
    }
    expect(decisions).toBe(1);
    expect(stepUps).toBe(1);

    if (refreshed === 'pending') {
      for (const width of [1440, 390]) {
        await page.setViewportSize({ width, height: 1200 });
        await shoot(page, '[data-testid="access-approval-apr_wait"]', `operator-approval-refused-${width}`);
      }
      await approve.click();
      await factor.fill(code);
      await section.getByRole('button', { name: 'Verify code', exact: true }).click();
      await expect.poll(() => decisions).toBe(2);
      await expect(approve).toBeEnabled();
      expect(stepUps).toBe(2);
    }
  });
}

test('owner reviews a T2 request with its digest and source, and approves or rejects it after a step-up', async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 1440, height: 1600 });
  await stubNetworkedOwner(page);
  const approvals = await stubApprovalRoutes(page);
  /** Built at runtime: a one-time code is never a source literal. */
  const code = String(100_000 + Math.floor(Math.random() * 899_999));

  // The push notification's link opens Settings > Access with the request in focus.
  await page.goto('/#/workspace/settings/access?approval=apr_web', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  const access = page.getByTestId('access-area');
  await expect(access.getByRole('heading', { name: 'Waiting requests' })).toBeVisible({ timeout: 30_000 });
  const section = page.getByTestId('operator-single-sheet').getByTestId('access-operator-approvals');

  const waiting = section.getByTestId('access-approval-apr_wait');
  await expect(section.getByTestId('access-approval-sentence-apr_wait')).toHaveText('Delete card AGT-12');
  await expect(section.getByTestId('approval-undo-apr_wait')).toBeVisible();
  await expect(section.getByTestId('access-approval-notice-apr_web')).toHaveText('Values that look like secrets are hidden.');
  await expect(section.getByTestId('access-approval-request-apr_wait')).toBeHidden();
  await section.getByTestId('approval-show-request-apr_wait').click();
  await expect(section.getByTestId('access-approval-request-apr_wait')).toBeVisible();
  await expect(waiting).toContainText('T2 high risk');
  await expect(waiting).toContainText('Delete data');
  await expect(section.getByTestId('access-approval-request-apr_wait')).toHaveText('DELETE /api/tasks/AGT-12?project=PROJ-001');
  await expect(section.getByTestId('access-approval-digest-apr_wait')).toHaveText(`sha256:${'4c1d9e07'.repeat(8)}`);
  await expect(waiting).toContainText('project:PROJ-001/task:AGT-12');
  await expect(waiting).toContainText('operator-agent:opa_release/session:ses_morning');
  await expect(section.getByTestId('access-approval-source-apr_wait')).toHaveText('Owner chat');
  await expect(section.getByTestId('access-approval-reason-apr_wait')).toHaveText('Remove the duplicate card');

  const web = section.getByTestId('access-approval-apr_web');
  await expect(web).toHaveAttribute('data-focused', 'true');
  await expect(section.getByTestId('access-approval-source-apr_web')).toHaveText('Web page');
  await expect(section.getByTestId('access-approval-source-apr_web')).toHaveAttribute('data-tone', 'untrusted');
  await expect(web).toContainText('can propose an action, never authorize it');
  await expect(section.getByTestId('access-approval-parameters-apr_web')).toContainText('"value": "[masked]"');
  await expect(section.getByTestId('access-approval-reason-apr_web')).toHaveText('Not stated');
  await expect(section.getByTestId('access-approval-apr_done')).toContainText('Ran, answered 200');
  await shoot(page, '[data-testid="operator-single-sheet"]', 'operator-approvals');

  await section.getByTestId('access-approval-note-apr_wait').fill('Duplicate confirmed');
  await expect(section.getByTestId('access-approval-code')).toHaveCount(0);
  await section.getByTestId('access-approval-approve-apr_wait').click();
  await expect(section.getByTestId('step-up-action')).toContainText('You confirm: approve Delete data');
  await shoot(page, '[data-testid="operator-single-sheet"]', 'operator-approvals-confirm');
  await section.getByTestId('access-approval-code').fill(code);
  await section.getByRole('button', { name: 'Verify code', exact: true }).click();
  await expect(section.getByTestId('access-approval-apr_wait')).toHaveAttribute('data-state', 'approved');
  await expect(section.getByTestId('access-approval-apr_wait')).toContainText('Waiting for the agent to run it');
  expect(approvals.stepUps).toEqual([{ code,
    purpose: purposeOf('operator-approval.decide', '/api/auth/iam/operator-approvals/apr_wait/approve', { note: 'Duplicate confirmed' }) }]);
  expect(approvals.decisions.map(item => [item.id, item.decision, item.body])).toEqual([['apr_wait', 'approve', { note: 'Duplicate confirmed' }]]);
  // The decision carries only the note; the server takes the deciding actor from the session
  // and ignores the browser's client id header (OperatorApprovalFlowTests).
  expect(Object.keys(approvals.decisions[0].body as object)).toEqual(['note']);
  await expect(section.getByTestId('access-approval-code')).toHaveCount(0);

  await section.getByTestId('access-approval-reject-apr_web').click();
  await expect(section.getByTestId('step-up-action')).toContainText('You confirm: deny Change secrets');
  await section.getByTestId('access-approval-code').fill(code);
  await section.getByRole('button', { name: 'Verify code', exact: true }).click();
  await expect(section.getByTestId('access-approval-apr_web')).toHaveAttribute('data-state', 'rejected');
  await expect(section.getByTestId('access-approvals-empty')).toBeVisible();
  await expect(section.getByTestId('access-approval-linked')).toContainText('rejected: Change secrets');
  expect(approvals.stepUps).toHaveLength(2);
  await shoot(page, '[data-testid="operator-single-sheet"]', 'operator-approvals-decided');
});

/** AGT-4747: each waiting request names its confirmation level; a click request is approved without a step-up. */
test('owner approves a click-level request with a click and sees the level of each request', async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 1440, height: 1600 });
  await stubNetworkedOwner(page);
  const approvals = await stubApprovalRoutes(page);
  Object.assign(approvals.approvals[0], { level: 'click', actor: 'service-account:sa_ops_token' });
  Object.assign(approvals.approvals[1], { level: 'second-factor' });

  await page.goto('/#/workspace/settings/access?approval=apr_wait', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  const section = page.getByTestId('operator-single-sheet').getByTestId('access-operator-approvals');
  await expect(section.getByTestId('access-approval-level-apr_wait')).toHaveText('Click', { timeout: 30_000 });
  await expect(section.getByTestId('access-approval-level-apr_web')).toHaveText('Second factor');
  await expect(section.getByTestId('access-approval-apr_wait')).toContainText('service-account:sa_ops_token');
  await expect(section.getByText('A Click request is decided with a click.', { exact: false })).toBeVisible();
  await shoot(page, '[data-testid="operator-single-sheet"]', 'operator-approvals-levels');

  await section.getByTestId('access-approval-approve-apr_wait').click();
  await expect(section.getByTestId('access-approval-apr_wait')).toHaveAttribute('data-state', 'approved');
  expect(approvals.stepUps).toEqual([]);
  expect(approvals.decisions.map(item => [item.id, item.decision])).toEqual([['apr_wait', 'approve']]);
});

test('owner opens and closes a break-glass window with two fresh factor checks', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1400 });
  await stubNetworkedOwner(page);
  const windows: Array<Record<string, unknown>> = [];
  const checks: unknown[] = [];
  const sealed = ['bg', Math.random().toString(36).slice(2), Math.random().toString(36).slice(2)].join('.');
  await page.route(url => url.pathname === '/api/auth/step-up', route => {
    checks.push(route.request().postDataJSON());
    return json(route, {});
  });
  await page.route(url => url.pathname.startsWith('/api/auth/iam/break-glass'), route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (request.method() === 'GET') return json(route, windows);
    if (path.endsWith('/credential')) return json(route, { credential: sealed });
    if (path.endsWith('/close')) {
      windows[0].closedAt = '2026-11-04T09:30:00Z';
      windows[0].reviewCardId = 'AGT-9000';
      return json(route, windows[0]);
    }
    // The first confirmation of the window is refused as expired.
    if (checks.length < 3) return json(route, { error: 'step-up-required' }, 403);
    const body = request.postDataJSON() as { credential: string; sessionIds: string[]; project: string; lifetimeHours: number };
    expect(body).toEqual({ credential: sealed, sessionIds: ['ses_morning'], project: 'PROJ-001', lifetimeHours: 2 });
    windows.push({ id: 'bgw_demo', sessionIds: body.sessionIds, project: body.project,
      openedAt: '2026-11-04T09:00:00Z', expiresAt: '2026-11-04T11:00:00Z', closedAt: null, reviewCardId: null });
    return json(route, windows[0]);
  });
  const access = await openAccess(page);
  const section = access.getByTestId('access-break-glass');
  await expect(section).toBeVisible();
  const code = String(100_000 + Math.floor(Math.random() * 899_999));
  await section.getByTestId('break-glass-issue').click();
  await expect(section.getByTestId('step-up-action')).toHaveText('You confirm: issue a new sealed break-glass credential.');
  await section.getByTestId('break-glass-code').fill(code);
  await section.getByRole('button', { name: 'Verify and issue', exact: true }).click();
  await expect(section.getByTestId('break-glass-issued')).toContainText(sealed);
  await section.getByTestId('break-glass-credential').fill(sealed);
  await section.getByTestId('break-glass-sessions').fill('ses_morning');
  await section.getByTestId('break-glass-project').fill('PROJ-001');
  await section.getByTestId('break-glass-open').click();
  await expect(section.getByTestId('step-up-action')).toHaveText('You confirm: open a break-glass window of 2 hours for ses_morning in PROJ-001.');
  await section.getByTestId('break-glass-code').fill(code);
  await section.getByRole('button', { name: 'Verify and open', exact: true }).click();
  await expect(section.getByRole('alert')).toContainText('Verify again');
  await expect(section.getByText('Verification completed.', { exact: true })).toHaveCount(0);
  await shootDialog(page, 'section[aria-labelledby="access-break-glass-title"]', 'break-glass-verification-required');
  await section.getByTestId('break-glass-code').fill(code);
  await section.getByRole('button', { name: 'Verify and open', exact: true }).click();
  await expect(section.getByTestId('break-glass-windows')).toContainText('ses_morning');
  const windowPurpose = purposeOf('break-glass.window.open', '/api/auth/iam/break-glass/windows',
    { credential: sealed, sessionIds: ['ses_morning'], project: 'PROJ-001', lifetimeHours: 2 });
  expect(checks).toEqual([
    { code, purpose: purposeOf('break-glass.credential.issue', '/api/auth/iam/break-glass/credential', {}) },
    { code, purpose: windowPurpose }, { code, purpose: windowPurpose },
  ]);
  await shoot(page, 'section[aria-labelledby="access-break-glass-title"]', 'break-glass-open');
  await section.getByRole('button', { name: 'Close' }).click();
  await expect(section.getByTestId('break-glass-windows')).toContainText('AGT-9000');
  await shoot(page, 'section[aria-labelledby="access-break-glass-title"]', 'break-glass-closed');
});

for (const [kind, label] of [['tpm', 'TPM key (not yet verified on real hardware)'], ['secure-enclave', 'Secure Enclave key (not yet verified on real hardware)'], ['memory', 'Memory key']]) {
  test(`hardware binding ${kind} appears on confirmation and session rows in both themes`, async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 1200 });
    mkdirSync(resultDir, { recursive: true });
    const state = await stubNetworkedOwner(page);
    const thumb = 'NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs';
    const agent = state.agents[0];
    Object.assign(agent.sessions[0], { device: { deviceId: 'device-hardware', label: 'agent@workstation', bindingKind: kind,
      keyThumbprint: thumb, deviceKeyThumbprint: kind === 'memory' ? null : thumb,
      requestedAddress: '198.51.100.7', confirmedAddress: '198.51.100.7', signInId: 'signin-hardware' } });
    await page.route('**/api/auth/iam/operator-sign-ins/lookup', route => json(route, {
      signInId: 'signin-hardware', userCode: 'WDJB-MJHT', state: 'pending', deviceLabel: 'agent@workstation',
      keyThumbprint: thumb, deviceKeyThumbprint: kind === 'memory' ? null : thumb, bindingKind: kind,
      knownForAgentIds: [], requestedAgent: agent.name, requestedAgentId: agent.id, requestedClasses: [],
      requestedAddress: '198.51.100.7', browserAddress: '198.51.100.7', addressMatches: true,
      createdAt: created, expiresAt: new Date(Date.now() + 600_000).toISOString(), lifetimeHours: [1, 8], defaultLifetimeHours: 8,
      agents: [{ id: agent.id, name: agent.name }],
    }));
    const access = await openAccess(page);
    const row = access.getByTestId(`access-operator-session-device-${agent.sessions[0].id}`);
    await expect(row).toContainText(label);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await row.screenshot({ path: join(resultDir, `binding-${kind}-session-${theme}--mocked.png`) });
    }
    await page.goto('/#/terminal-sign-in?code=WDJBMJHT');
    await expect(page.getByTestId('terminal-sign-in-binding')).toHaveText(label);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.getByTestId('terminal-sign-in').screenshot({ path: join(resultDir, `binding-${kind}-confirmation-${theme}--mocked.png`) });
    }
  });
}

test('terminal sign-in without an operator agent explains why and links to Operator agents', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1200 });
  mkdirSync(resultDir, { recursive: true });
  const state = await stubNetworkedOwner(page);
  const agent = state.agents[0];
  let agents: { id: string; name: string }[] = [];
  await page.route('**/api/auth/iam/operator-sign-ins/lookup', route => json(route, {
    signInId: 'signin-empty', userCode: 'WDJB-MJHT', state: 'pending', deviceLabel: 'agent@workstation',
    keyThumbprint: 'NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs', knownForAgentIds: [], requestedAgent: null, requestedAgentId: null,
    requestedClasses: [], requestedAddress: '198.51.100.7', browserAddress: '198.51.100.7', addressMatches: true,
    createdAt: created, expiresAt: new Date(Date.now() + 600_000).toISOString(), lifetimeHours: [8], defaultLifetimeHours: 8, agents,
  }));
  await page.goto('/#/terminal-sign-in?code=WDJBMJHT');
  const panel = page.getByTestId('terminal-sign-in');
  await expect(panel.getByTestId('terminal-sign-in-no-agents')).toContainText('No operator agent is available. Create one first.');
  await expect(panel.getByTestId('terminal-sign-in-agent')).toHaveCount(0);
  await expect(panel.getByTestId('terminal-sign-in-factor')).toHaveCount(0);
  await expect(panel.getByTestId('terminal-sign-in-confirm')).toHaveCount(0);
  await expect(panel.getByTestId('terminal-sign-in-deny')).toBeVisible();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await panel.screenshot({ path: join(resultDir, `terminal-sign-in-no-agent-${theme}--mocked.png`) });
  }
  await panel.getByTestId('terminal-sign-in-create-agent').click();
  // AGT-5022: the link's overlay route forwards to the Users page.
  await expect(page).toHaveURL(/#\/users$/);
  await expect(page.locator('#access-operators')).toBeInViewport();

  // With an agent but nothing chosen yet, the grey Confirm names the missing step.
  agents = [{ id: agent.id, name: agent.name }, { id: 'opa_second', name: 'second agent' }];
  await page.goto('/#/terminal-sign-in?code=WDJBMJHT');
  await expect(panel.getByTestId('terminal-sign-in-confirm')).toBeDisabled();
  await expect(panel.getByTestId('terminal-sign-in-confirm-reason')).toHaveText('Choose an operator agent.');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await panel.screenshot({ path: join(resultDir, `terminal-sign-in-confirm-reason-${theme}--mocked.png`) });
  }
  await panel.getByTestId('terminal-sign-in-agent').selectOption(agent.id);
  await expect(panel.getByTestId('terminal-sign-in-confirm-reason')).toContainText('Compare the code with your terminal');
  await panel.getByTestId('terminal-sign-in-code-match').check();
  await expect(panel.getByTestId('terminal-sign-in-confirm')).toBeEnabled();
  await expect(panel.getByTestId('terminal-sign-in-confirm-reason')).toHaveCount(0);
});

/** AGT-4748: one catalogued operation of the levels page as the server lists it. */
function levelEntry(operation: string, title: string, level: string, overrides: Record<string, unknown> = {}) {
  return {
    operation, title, tier: 'T1', level, defaultLevel: level, changeable: true, floor: 'free', refusedToOperatorSessions: false,
    changedAt: null as string | null, changedBy: null as string | null, ...overrides,
  };
}

test('owner flips confirmation levels on one page and saves them with one second factor', async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 1440, height: 1600 });
  await stubNetworkedOwner(page);
  const levels = [
    levelEntry('observe', 'Read board', 'free', { tier: 'T0', changeable: false }),
    levelEntry('card.archive', 'Archive a card', 'free'),
    levelEntry('card.accept-override', 'Accept a card with an override', 'click', { tier: 'T2', floor: 'click' }),
    levelEntry('card.archive-override', 'Archive a card with a written reason', 'free', { tier: 'T2' }),
    levelEntry('stage.deploy', 'Deploy a gate-verified commit to stage', 'free'),
    levelEntry('production.promote', 'Promote a commit', 'click', { changedAt: '2026-12-06T10:00:00Z', changedBy: 'usr_owner' }),
    levelEntry('gate.rerun', 'Re-run a gate', 'free'),
    levelEntry('project.route-request.apply', 'Confirm one scoped route operation', 'free', { tier: 'T2' }),
    levelEntry('secrets.change', 'Change secrets', 'second-factor', { tier: 'T2' }),
    levelEntry('access.change', 'Change access', 'second-factor', { tier: 'T2', changeable: false }),
  ];
  const saves: unknown[] = [];
  const stepUps: unknown[] = [];
  await page.route(url => url.pathname === '/api/auth/step-up', route => { stepUps.push(route.request().postDataJSON()); return json(route, {}); });
  await page.route(url => url.pathname === '/api/auth/iam/operator-confirmation-levels', route => {
    if (route.request().method() === 'GET') return json(route, levels);
    const body = route.request().postDataJSON() as { changes: { operation: string; level: string }[] };
    saves.push(body);
    const saved = body.changes.map(change => Object.assign(levels.find(entry => entry.operation === change.operation)!,
      { level: change.level, changedAt: '2026-12-07T09:00:00Z', changedBy: 'usr_owner' }));
    return json(route, saved);
  });
  const code = String(100_000 + Math.floor(Math.random() * 899_999));

  // The switch every level refusal names opens the page at this section.
  await page.goto('/#/workspace/settings/access?section=confirmation-levels', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  const section = page.getByTestId('access-confirmation-levels');
  await expect(section).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('access-area').getByRole('heading', { name: 'Confirmation levels' })).toBeInViewport();
  await expect(section.getByTestId('access-levels-group-cards')).toContainText('Archive a card');
  await expect(section.getByTestId('access-levels-group-deploy-hosts')).toContainText('Promote to production');
  await expect(section.getByTestId('access-level-meta-production.promote')).toContainText('Changed by Owner');
  await expect(section.getByTestId('access-level-reason-observe')).toHaveText('Fixed at Free: reading is never asked.');
  await expect(section.getByTestId('access-level-card.accept-override-free')).toBeDisabled();
  await expect(section.getByTestId('access-level-reason-card.accept-override')).toContainText('At least Click');
  for (const level of ['free', 'click', 'second-factor'])
    await expect(section.getByTestId(`access-level-card.archive-override-${level}`)).toBeEnabled();
  await expect(section.getByTestId('access-levels-idle')).toBeVisible();
  await shoot(page, '[data-testid="access-confirmation-levels"]', 'confirmation-levels');

  await section.getByTestId('access-level-card.archive-click').click();
  await section.getByTestId('access-level-stage.deploy-second-factor').click();
  await expect(section.getByTestId('access-levels-pending')).toHaveText('2 unsaved changes');
  await section.getByTestId('access-levels-note').fill('Archive and stage need a look this week');
  await section.getByTestId('access-levels-save').click();
  await expect(section.getByTestId('access-levels-confirm')).toContainText('You confirm: set Archive a card to Click,');
  await shootDialog(page, '[data-testid="access-levels-save-bar"]', 'confirmation-levels-save');
  expect(saves).toEqual([]);

  await section.getByTestId('access-levels-code').fill(code);
  await section.getByRole('button', { name: 'Verify and save' }).click();
  await expect(section.getByTestId('access-levels-saved')).toContainText('Saved 2 changes.');
  expect(stepUps).toEqual([{ code, purpose: purposeOf('confirmation-level.change', '/api/auth/iam/operator-confirmation-levels', saves[0], 'PUT') }]);
  expect(saves).toEqual([{
    changes: [{ operation: 'card.archive', level: 'click' }, { operation: 'stage.deploy', level: 'second-factor' }],
    note: 'Archive and stage need a look this week',
  }]);
  await expect(section.getByTestId('access-level-card.archive-click')).toHaveAttribute('aria-pressed', 'true');
  await expect(section.getByTestId('access-levels-history')).toContainText('Owner set Archive a card to Click');
});

test('owner confirms several waiting requests at once with one second factor', async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 1440, height: 1600 });
  await stubNetworkedOwner(page);
  const approvals = await stubApprovalRoutes(page);
  Object.assign(approvals.approvals[0], { level: 'second-factor' });
  Object.assign(approvals.approvals[1], { level: 'click' });
  const bulk: unknown[] = [];
  await page.route(url => url.pathname === '/api/auth/iam/operator-approvals/decide', route => {
    const body = route.request().postDataJSON() as { approve: boolean; items: { id: string; note?: string }[] };
    bulk.push(body);
    return json(route, body.items.map(item => {
      const target = approvals.approvals.find(candidate => candidate.id === item.id)!;
      Object.assign(target, { state: body.approve ? 'approved' : 'rejected', decidedBy: 'usr_owner', decidedAt: '2026-11-04T09:06:00Z',
        decisionNote: item.note ?? null, approvalExpiresAt: body.approve ? '2026-11-04T09:21:00Z' : null });
      return { id: item.id, approval: target, error: null, message: null };
    }));
  });
  const code = String(100_000 + Math.floor(Math.random() * 899_999));

  const access = await openAccess(page);
  const section = access.getByTestId('access-operator-approvals');
  await expect(access.getByRole('heading', { name: 'Waiting requests' })).toBeVisible();
  await expect(section.getByTestId('access-approvals-confirm-selected')).toBeDisabled();
  await expect(section.getByTestId('access-approvals-bar-hint')).toHaveText('Select requests to confirm or deny several at once.');
  await section.getByTestId('access-approvals-select-all').check();
  await expect(section.getByTestId('access-approvals-bar-hint')).toHaveText(
    '2 selected. One second factor confirms or denies all of them. 1 of them does not show all content.');
  await section.getByTestId('access-approval-note-apr_web').fill('Rotation agreed');
  await section.getByTestId('access-approvals-confirm-selected').click();
  await expect(section.getByTestId('access-approvals-awaiting')).toContainText('You confirm: approve these 2 requests: ');
  await expect(section.getByTestId('access-approval-code')).toBeFocused();
  await shootDialog(page, '[data-testid="access-operator-approvals"]', 'waiting-requests-bulk');
  expect(bulk).toEqual([]);

  await section.getByTestId('access-approval-code').fill(code);
  await section.getByRole('button', { name: 'Verify code', exact: true }).click();
  await expect(section.getByTestId('access-approval-apr_wait')).toHaveAttribute('data-state', 'approved');
  await expect(section.getByTestId('access-approval-apr_web')).toHaveAttribute('data-state', 'approved');
  await expect(section.getByTestId('access-approvals-empty')).toContainText('raise its level under Confirmation levels');
  expect(approvals.stepUps).toEqual([{ code, purpose: purposeOf('operator-approval.decide', '/api/auth/iam/operator-approvals/decide', bulk[0]) }]);
  expect(approvals.decisions).toEqual([]);
  expect(bulk).toEqual([{ approve: true, items: [{ id: 'apr_wait' }, { id: 'apr_web', note: 'Rotation agreed' }] }]);
});

test('owner creates an operator API token and gets a setup line without the token in it', async ({ page, context }) => {
  test.setTimeout(90_000);
  await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.setViewportSize({ width: 1440, height: 1400 });
  await stubNetworkedOwner(page);
  const secret = ['api', 'tok_ops', Math.random().toString(36).slice(2)].join('.');
  const created: unknown[] = [];
  await page.route(url => url.pathname === '/api/auth/api-tokens', route => {
    const body = route.request().postDataJSON() as { name: string; role: string; projects: string[]; expiresAt: string };
    created.push(body);
    return json(route, {
      token: { id: 'tok_ops', name: body.name, role: body.role, projects: body.projects, createdBy: 'usr_owner', createdAt: '2026-12-07T09:00:00Z',
        expiresAt: body.expiresAt, lastUsedAt: null, revokedAt: null },
      secret,
    });
  });

  const access = await openAccess(page);
  await access.getByTestId('access-api-token-open').click();
  const form = page.getByTestId('access-api-token-form');
  await expect(form.getByTestId('access-api-token-role-help-operator')).toContainText('Runs the board through studio-op');
  await expect(form.getByTestId('access-api-token-role-help-viewer')).toHaveText('Reads boards, cards, runs and logs. It cannot change anything.');
  await expect(form.getByTestId('access-api-token-create')).toBeDisabled();
  await expect(form.getByTestId('access-api-token-missing')).toHaveText('Name the token after the tool or host that uses it.');
  await form.getByTestId('access-api-token-name').fill('studio-op on build host');
  await shoot(page, '[data-testid="access-detail-panel"]', 'api-token-form');
  await form.getByTestId('access-api-token-create').click();

  const issued = page.getByTestId('access-api-token-issued');
  await expect(issued.getByTestId('access-api-token-issued-value')).toHaveText(secret);
  const line = issued.getByTestId('access-api-token-setup-line');
  await expect(line).toContainText('cat > ~/.config/agent-studio/operator-token');
  await expect(line).toContainText('~/.config/agent-studio/studio-op.json');
  await expect(line).not.toContainText(secret);
  await issued.getByTestId('access-api-token-setup-copy').click();
  await expect(issued.getByTestId('access-api-token-setup-copy')).toHaveText('Copied');
  expect(await page.evaluate(() => navigator.clipboard.readText())).not.toContain(secret);
  expect(created).toEqual([expect.objectContaining({ name: 'studio-op on build host', role: 'operator', projects: ['*'] })]);
  await shoot(page, '[data-testid="access-detail-panel"]', 'api-token-issued');
});

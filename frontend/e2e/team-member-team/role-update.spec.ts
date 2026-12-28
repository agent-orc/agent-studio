import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { setSettledTheme } from '../helpers/theme';

/** AGT-5654: a role revision a member took over by itself, and one that waits for the Owner. */
const resultDir = process.env.JOB_RESULTS_DIR || 'test-results/team-member-team';
/** `before` captures the page without checking the new texts. */
const phase = process.env.ROLE_UPDATE_CAPTURE === 'before' ? 'before' : 'after';
const at = '2026-12-13T10:00:00Z';
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'DEMO',
  workspaceId: 'ws-demo', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-demo', displayName: 'Demo workspace', sortOrder: 0, isDefault: true,
  color: null, createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const attributes = { focus: { audits: 60, backups: 40 }, autonomy: 'A1', riskAppetite: 'low', thoroughness: 3, signalThreshold: 40 };

const member = (roleId: string, name: string, title: string, charter: string, revision: string, role: object, activation: object) => ({
  id: roleId, title, aspect: roleId, kind: 'team-member', source: 'catalogue', revision: '2026.12.6', adoptableRevision: null,
  descriptor: { title, charter, cadence: { report: 'P7D' }, budget: { tokensPerWeek: 40_000 }, attributes },
  activation: { teamMemberId: `prs_${name.toLowerCase()}`, instanceId: `prs_${name.toLowerCase()}`, roleId, name, displayName: name,
    handle: `@${name.toLowerCase()}-demo`, place: { kind: 'project', id: project.id }, state: 'active', descriptorRevision: revision,
    activationRevision: 1, attributes, allowance: { tokensPerWeek: 40_000 }, ...activation },
  ...role,
});
const activated = { at: '2026-11-20T08:00:00Z', actor: 'owner', action: 'activate', state: 'shadow', descriptorRevision: '2026.12.5' };
const members = [
  member('quality-lead', 'Quinn', 'Quality lead', 'Watch the quality of delivered work. Read the bug counts of each project first '
    + 'and compare them with the history and the goals.', '2026.12.6', {}, { activationRevision: 2, history: [activated,
    { at: '2026-12-12T18:42:00Z', actor: 'studio', action: 'adopted', state: 'active', descriptorRevision: '2026.12.6',
      previousRevision: '2026.12.5', changedFields: ['charter', 'skills.quality-review.version'] }] }),
  member('operations-warden', 'Wren', 'Operations warden', 'Keep the installation recoverable. Watch backups, restore tests '
    + 'and credential age, and report each gap with evidence.', '2026.12.5', { adoptableRevision: '2026.12.6', needsOwner: [
    { field: 'budget.tokensPerWeek', from: 40_000, to: 60_000 },
    { field: 'operations', from: ['observe'], to: ['observe', 'card.plan'] },
    { field: 'scope.areas', from: ['operations.backups'], to: ['operations.backups', 'access.credentials'] },
  ] }, { history: [activated] }),
];

async function openCharter(page: Page, roleId: string): Promise<void> {
  await page.route(url => url.pathname === '/healthz', route => route.fulfill({ status: 200, contentType: 'text/plain', body: 'Healthy' }));
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'role-mock', connectionToken: 'role-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => { if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e'); });
  });
  await page.context().route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname;
    const json = (body: unknown) => route.fulfill({ json: body });
    if (path === '/api/v1/studio/auth/status') return json({ profile: 'local', bootstrapRequired: false, authenticated: true,
      user: { id: 'owner', role: 'owner', displayName: 'Studio Owner' } });
    if (path === '/api/decision-records' || path === '/api/auth/iam/operator-agents') return json([]);
    if (path === '/api/magazine/owner-notifications') return json({ notices: [] });
    if (path === '/api/v1/management/remote-hosts' || path === '/api/deploy/run-hosts' || path.startsWith('/api/bus/')) return json([]);
    if (/\/api\/(tags|clients|watch-paths)\/?$/.test(path) || /\/api\/(?:tasks|jobs)$/.test(path)) return json([]);
    if (path.startsWith('/api/v1/management/') && !path.endsWith('/credential-inventory')) return json([]);
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path === '/api/usage/cockpit') return json({ workspaceId: 'ws-demo', clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at, sessions: [] });
    if (path.endsWith('/cli/quota')) return json({ at, ttlSeconds: 600, snapshots: [] });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    if (path.endsWith('/quota/admission')) return json({ workspaceId: 'ws-demo', projects: [],
      workspace: { projectId: null, project: null, status: 'ok', message: null, overrideActive: false,
        codingAllowed: true, hostingAllowed: true, limited: false } });
    if (path.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    if (path.startsWith('/api/admin/instructions/team-members/')) return json({ teamMemberId: path.split('/').at(-1), title: '',
      owned: [], reads: [], history: { state: 'ready', refreshedAt: null, reason: null, releasesKnown: true } });
    return json({});
  });
  await page.route(url => ['/api/v1/workspaces', '/api/workspaces'].includes(url.pathname), route => route.fulfill({ json: [workspace] }));
  await page.route(url => url.pathname === '/api/v1/projects', route => route.fulfill({ json: [project] }));
  await page.route('**/api/v1/studio/board*', route => route.fulfill({ json: { backlog: [], preparation: [], orchestratorPrep: [],
    ready: [], progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [],
    completed: [], archive: [], gitStateAt: null, stale: false } }));
  await page.route('**/api/workspaces/ws-demo/team-members**', route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith('/budget')) return route.fulfill({ json: { poolTokens: 400_000, usedTokens: 20_000,
      startUtc: '2026-12-07T00:00:00Z', endUtc: '2026-12-14T00:00:00Z',
      teamMembers: Object.fromEntries(members.map(entry => [entry.id, { usedTokens: 10_000, allowanceTokens: 40_000 }])) } });
    if (/\/(items|reports|ratings|issues|decks|reviews)$/.test(path)) return route.fulfill({ json: [] });
    if (!path.endsWith('/team-members')) return route.fulfill({ status: 404, json: {} });
    return route.fulfill({ json: { workspaceId: 'ws-demo', modelCategories: ['Balanced', 'Frontier'],
      teamMembers: members, instances: members.map(entry => entry.activation) } });
  });
  await page.goto('/#/workspace/team?tab=people', { waitUntil: 'domcontentloaded', timeout: 60_000 });
  await page.getByTestId(`team-node-${roleId}`).click({ timeout: 60_000 });
  await page.getByTestId('team-member-details').getByRole('button', { name: 'Open member' }).click();
  await page.getByTestId('team-member-tabs').getByRole('button', { name: 'Charter', exact: true }).click();
}

for (const width of [1280, 390]) {
  for (const [roleId, view] of [['quality-lead', 'took-over'], ['operations-warden', 'needs-owner']] as const) {
    test(`${view} role revision is readable at ${width} px in both themes`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1200 });
      await openCharter(page, roleId);
      const charter = page.locator('.team-charter');
      await expect(charter.getByRole('heading', { name: 'Revision history' })).toBeVisible();
      if (phase === 'after' && view === 'took-over') {
        const change = charter.getByRole('listitem').filter({ hasText: 'Took over revision 2026.12.6 by itself' });
        await expect(change.locator('time')).toHaveAttribute('datetime', '2026-12-12T18:42:00Z');
        await expect(change).toContainText('Changed: charter, version of the skill quality-review');
        await expect(charter.getByTestId('team-member-needs-owner')).toHaveCount(0);
      }
      if (phase === 'after' && view === 'needs-owner') {
        const asks = charter.getByTestId('team-member-needs-owner');
        await expect(asks.getByRole('listitem')).toHaveText(['Asks for a higher weekly budget: 40,000 to 60,000 tokens',
          'Asks for new rights: plan cards', 'Asks for a wider scope: access.credentials']);
        await expect(charter.getByRole('button', { name: 'Adopt revision 2026.12.6' })).toBeVisible();
      }
      expect(await charter.evaluate(element => element.scrollWidth <= element.clientWidth
        && element.getBoundingClientRect().right <= innerWidth), 'nothing is cut off').toBe(true);
      const folder = join(resultDir, view);
      mkdirSync(folder, { recursive: true });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        // One frame for both phases, so the before and after pictures line up.
        const box = (await charter.boundingBox())!;
        await page.screenshot({ path: join(folder, `${phase}-${width}-${theme}.png`),
          clip: { x: box.x, y: box.y, width: box.width, height: width === 390 ? 750 : 670 } });
      }
    });
  }
}

import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { setTheme } from '../helpers/theme';

/** AGT-4984: the team page line per member with People partner's last monthly review and its open proposals. */
const resultDir = process.env.JOB_RESULTS_DIR || 'test-results/team-member-team';
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'DEMO',
  workspaceId: 'ws-demo', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-demo', displayName: 'Demo workspace', sortOrder: 0, isDefault: true,
  color: null, createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const attributes = { focus: { audits: 60, backups: 40 }, autonomy: 'A1', riskAppetite: 'low', thoroughness: 3, signalThreshold: 40 };
const member = (instanceId: string, roleId: string, title: string, name: string, place: { kind: string; id: string }) => ({
  id: instanceId, title, aspect: roleId, kind: 'team-member', revision: '1', adoptableRevision: null,
  descriptor: { title, charter: `Review ${roleId} evidence.`, cadence: { report: 'P7D' }, budget: { tokensPerWeek: 100_000 }, attributes },
  activation: { teamMemberId: instanceId, instanceId, roleId, name, handle: `@${name.toLowerCase()}-demo`, place, state: 'active',
    descriptorRevision: '1', activationRevision: 1, attributes, allowance: { tokensPerWeek: 100_000 },
    history: [{ at: '2026-11-01T08:00:00Z', action: 'activate', state: 'active', descriptorRevision: '1' }] },
});
const members = [
  member('prs_quinn', 'quality-lead', 'Quality lead', 'Quinn', { kind: 'project', id: project.id }),
  member('prs_wren', 'cost-controller', 'Cost controller', 'Wren', { kind: 'project', id: project.id }),
  member('prs_kestrel', 'chief-of-staff', 'Chief of staff', 'Kestrel', { kind: 'workspace', id: workspace.id }),
];
const reviews = [
  { memberId: 'prs_quinn', projectId: project.id, month: '2026-12', atUtc: '2026-12-01T06:00:00Z',
    summary: '32 runs on 26 days, 14 notes (6 lessons), 15 decisions in four weeks (9 accepted, 3 overridden), '
      + 'average session USD 4.10 (team USD 2.05), 82,400 of 100,000 tokens this week. 1 proposal.',
    proposals: [{ decisionId: 'DEC-DEMO-17', kind: 'trim-sources', question: 'Trim the sources Quinn reads', status: 'open', choice: null,
      summary: 'Sessions cost USD 4.10 on average, more than half above the team average of USD 2.05. The largest sources of the '
        + 'last session were dossier:release-notes (9,120 tokens), case:41 (6,300 tokens), DEC-DEMO-9 (2,800 tokens). '
        + 'Stop reading dossier, watcher-case sources.', addressedTo: 'owner', excludedSources: ['dossier', 'watcher-case'] }] },
  { memberId: 'prs_wren', projectId: project.id, month: '2026-12', atUtc: '2026-12-01T06:00:00Z',
    summary: '9 runs on 9 days, 0 notes (0 lessons), 0 decisions in four weeks (0 accepted, 0 overridden), '
      + 'average session USD 1.20 (team USD 2.05), 31,000 of 100,000 tokens this week. 1 proposal.',
    proposals: [{ decisionId: 'DEC-DEMO-18', kind: 'retire', question: 'Retire Wren', status: 'open', choice: null,
      summary: 'No notes and no decisions in four weeks at a cost of USD 10.80. Retire the member and hand its notes, goals and relations to a successor.',
      addressedTo: 'prs_kestrel' }] },
  { memberId: 'prs_kestrel', projectId: null, month: '2026-12', atUtc: '2026-12-01T06:00:00Z',
    summary: '18 runs on 16 days, 9 notes (2 lessons), 6 decisions in four weeks (6 accepted, 0 overridden), '
      + 'average session USD 0.85 (team USD 2.05), 40,100 of 100,000 tokens this week. No proposal.', proposals: [] },
];
const preview = {
  id: 'd'.repeat(32), kind: 'team-member', objectId: 'prs_quinn', action: 'settings', atUtc: '2026-12-13T10:00:00Z',
  usedBy: [{ kind: 'goal', id: 'PROJ-002:DEMO-G2', label: 'Keep restore drills green', detail: 'Owner · DEMO-G2' }],
  unheldRelations: [], openCards: [], runningDecisions: [], weeklyCost: { beforeUsd: 4.1, afterUsd: 4.1, basis: 'measured' },
  violations: [], blocked: false,
};

async function setup(page: Page): Promise<{ accepted: { path: string; previewId: string | null }[] }> {
  const accepted: { path: string; previewId: string | null }[] = [];
  await page.route(url => url.pathname === '/healthz', route => route.fulfill({ status: 200, contentType: 'text/plain', body: 'Healthy' }));
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'reviews-mock', connectionToken: 'reviews-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => { if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e'); });
  });
  await page.context().route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname;
    const json = (body: unknown) => route.fulfill({ json: body });
    if (path === '/api/v1/studio/auth/status') return json({ profile: 'local', bootstrapRequired: false, authenticated: true,
      user: { id: 'owner', role: 'owner', displayName: 'Studio Owner' } });
    if (path === '/api/changes/preview') return json(preview);
    if (path === '/api/decision-records' || path === '/api/auth/iam/operator-agents') return json([]);
    if (path === '/api/magazine/owner-notifications') return json({ notices: [] });
    if (path === '/api/v1/management/remote-hosts' || path === '/api/deploy/run-hosts' || path.startsWith('/api/bus/')) return json([]);
    if (/\/api\/(tags|clients|watch-paths)\/?$/.test(path) || /\/api\/(?:tasks|jobs)$/.test(path)) return json([]);
    if (path.startsWith('/api/v1/management/') && !path.endsWith('/credential-inventory')) return json([]);
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path === '/api/usage/cockpit') return json({ workspaceId: 'ws-demo', clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at: '2026-12-13T10:00:00Z', sessions: [] });
    if (path.endsWith('/cli/quota')) return json({ at: '2026-12-13T10:00:00Z', ttlSeconds: 600, snapshots: [] });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    if (path.endsWith('/quota/admission')) return json({ workspaceId: 'ws-demo', projects: [],
      workspace: { projectId: null, project: null, status: 'ok', message: null, overrideActive: false,
        codingAllowed: true, hostingAllowed: true, limited: false } });
    if (path.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    const proposal = path.match(/\/team\/proposals\/([^/]+)\/accept$/);
    if (proposal) {
      accepted.push({ path, previewId: route.request().headers()['x-change-preview'] ?? null });
      return json({ id: proposal[1] });
    }
    return json({});
  });
  await page.route(url => ['/api/v1/workspaces', '/api/workspaces'].includes(url.pathname), route => route.fulfill({ json: [workspace] }));
  await page.route(url => url.pathname === '/api/v1/projects', route => route.fulfill({ json: [project] }));
  await page.route('**/api/v1/studio/board*', route => route.fulfill({ json: { backlog: [], preparation: [], orchestratorPrep: [],
    ready: [], progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [],
    completed: [], archive: [], gitStateAt: null, stale: false } }));
  await page.route('**/api/workspaces/ws-demo/team-members**', route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith('/reviews')) return route.fulfill({ json: reviews });
    if (path.endsWith('/budget')) return route.fulfill({ json: { poolTokens: 400_000, usedTokens: 120_000,
      startUtc: '2026-12-07T00:00:00Z', endUtc: '2026-12-14T00:00:00Z',
      teamMembers: Object.fromEntries(members.map(entry => [entry.id, { usedTokens: 40_000, allowanceTokens: 100_000 }])) } });
    if (/\/(items|reports|ratings|issues|decks)$/.test(path)) return route.fulfill({ json: [] });
    return route.fulfill({ json: { workspaceId: 'ws-demo', modelCategories: ['Balanced', 'Frontier'], teamMembers: members } });
  });
  await page.goto('/#/workspace/team?tab=manage', { waitUntil: 'domcontentloaded', timeout: 60_000 });
  await page.getByRole('button', { name: 'Open monthly reviews' }).click({ timeout: 60_000 });
  await expect(page.getByTestId('team-monthly-reviews')).toBeVisible();
  return { accepted };
}

test('the team page shows each member\'s monthly review line and open proposals in both themes', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  const fixture = await setup(page);
  const section = page.getByTestId('team-monthly-reviews');
  await expect(section.locator('.reviews__line')).toHaveCount(3);
  await expect(page.getByTestId('review-prs_quinn')).toContainText('Quinn');
  await expect(page.getByTestId('review-prs_quinn')).toContainText('1 open proposal');
  await expect(page.getByTestId('proposal-DEC-DEMO-18')).toContainText('the team top, or the Owner');
  await expect(page.getByTestId('review-prs_kestrel')).toContainText('No open proposals.');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await section.scrollIntoViewIfNeeded();
    await section.screenshot({ path: join(resultDir, `team-monthly-reviews-${theme}--mocked.png`) });
  }

  await page.getByTestId('proposal-review-DEC-DEMO-17').click();
  const confirm = page.getByTestId('change-preview-confirm');
  await expect(confirm).toBeEnabled();
  await setTheme(page, 'light');
  await page.getByTestId('proposal-DEC-DEMO-17').screenshot({ path: join(resultDir, 'team-monthly-reviews-accept-light--mocked.png') });
  await confirm.click();
  await expect(page.getByTestId('proposal-DEC-DEMO-17')).toHaveCount(0);
  expect(fixture.accepted).toEqual([{ path: '/api/projects/PROJ-002/team/proposals/DEC-DEMO-17/accept', previewId: 'd'.repeat(32) }]);
});

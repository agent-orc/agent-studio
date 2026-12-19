import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { DepartmentRow } from '../../src/app/features/team-member-team/departments-view/departments-view';
import type { DepartmentStatus, TeamMemberFigure } from '../../src/app/features/team-member-team/team-member-team-view/team-member-team.model';
import { setTheme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results/team-member-team';
const date = '2026-12-10T09:00:00Z';
const dayMs = 86_400_000;
const workspaceId = 'ws-departments';
const root = `/api/workspaces/${workspaceId}/team-members`;
const projects = ['Studio', 'Runner fleet'].map((displayName, index) => ({
  id: `PROJ-00${index + 1}`, displayName, workspaceId, sourceType: 'local-folder', shortCode: index ? 'FLT' : 'AGT',
  sortOrder: index, color: null, archived: false, urls: [], createdAt: date,
  storageLocation: `/tmp/departments-project-${index}`, repositoryPath: null, rootPath: null, repositoryUrl: null,
  cliDefault: null, modelDefault: null,
}));

function figure(name: string, value: number, unit: string, previousValue: number): TeamMemberFigure {
  return {
    name, value, unit, source: 'gate:weekly-summary',
    trend: { direction: value > previousValue ? 'up' : value < previousValue ? 'down' : 'flat',
      previousValue, previousAt: '2026-12-03T09:00:00Z' },
  };
}

function department(projectId: string, name: string, status: DepartmentStatus, statusReason: string,
  figures: TeamMemberFigure[], cause: NonNullable<DepartmentRow['nextWake']>['cause']): DepartmentRow {
  const instanceId = `prs_${name.toLowerCase()}`;
  return {
    projectId, name, instanceId, lastRunAtUtc: date, stubReason: null, nextWake: { atUtc: '2026-12-11T09:30:00Z', cause },
    report: { id: name, teamMemberId: name, instanceId, publishedAtUtc: date, status, statusReason, figures,
      state: 'published', reason: 'completed', template: 'department-v1', sessionsUsed: 1, tokensUsed: 8240,
      openItems: [], sourcesRead: ['gate:weekly-summary'], sourcesMissing: [] },
  };
}

const quality = department(projects[0].id, 'Quality', 'good', 'Gate pass rate rose and review churn fell.', [
  figure('Gate pass rate', 98, '%', 94), figure('Review rounds', 1.3, 'per card', 1.7), figure('Regressions', 1, 'issue', 1),
  figure('Verified changes', 36, 'cards', 32), figure('Test coverage', 87.6, '%', 86.9),
], 'self-set');
const rows: DepartmentRow[] = [
  quality,
  department(projects[0].id, 'Cost', 'watch', 'Weekly spend is approaching the guardrail.', [
    figure('Weekly spend', 231, 'USD', 205), figure('Cost per card', 6.42, 'USD', 6.28), figure('Budget used', 84, '%', 75),
  ], 'base-rhythm'),
  department(projects[1].id, 'Reliability', 'bad', 'One production runner is unavailable.', [
    figure('Availability', 97.4, '%', 99.5), figure('Open incidents', 2, 'incidents', 0), figure('Recovery time', 35, 'min', 16),
  ], 'alarm'),
  { projectId: projects[1].id, name: 'Documentation', instanceId: 'prs_docs', report: null, lastRunAtUtc: null,
    nextWake: { atUtc: '2026-12-11T15:00:00Z', cause: 'base-rhythm' }, stubReason: 'workspace-quota-warning' },
];

async function mockStudio(page: Page, requests: URL[]): Promise<void> {
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'department-fixture', connectionToken: 'department-fixture',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/**', route => {
    const url = new URL(route.request().url());
    const path = url.pathname;
    const json = (payload: unknown) => route.fulfill({ json: payload });
    if (path.endsWith('/auth/status')) return json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
    if (path === '/api/v1/workspaces' || path === '/api/workspaces') {
      return json([{ id: workspaceId, displayName: 'Product engineering', isDefault: true, color: null, sortOrder: 0, createdAt: date, projects }]);
    }
    if (path === '/api/v1/projects') return json(projects);
    if (path.endsWith('/milestones')) return json({ milestones: [], summary: { unreadCount: 0 } });
    if (path === '/api/usage/cockpit') return json({ workspaceId, clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at: date, sessions: [] });
    if (path === '/api/magazine/owner-notifications') return json({ notices: [] });
    if (path.endsWith('/quota/admission')) return json({ workspaceId, projects: [],
      workspace: { status: 'ok', reason: null, overrideActive: false, codingAllowed: true, hostingAllowed: true } });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path.endsWith('/cli/quota')) return json({ at: date, ttlSeconds: 600, snapshots: [] });
    if (path === root) return json({ teamMembers: [] });
    if (path === root + '/budget') return json({ teamMembers: {}, poolTokens: 0 });
    if (path === root + '/departments') return json(rows);
    if (path === root + '/instances/prs_quality/series') {
      requests.push(url);
      const metric = quality.report!.figures!.find(item => item.name === url.searchParams.get('figure'))!;
      const end = Date.parse(url.searchParams.get('to')!);
      const delta = metric.trend ? metric.value - metric.trend.previousValue : 0;
      const progression = [1.8, 1.4, 1.6, 1.1, 0.8, 1, 0];
      const points = [72, 59, 39, 24, 16, 8, 2].map((days, index) => ({
        at: new Date(end - days * dayMs).toISOString(), series: metric.name,
        data: { ...metric, value: Math.round((metric.value - progression[index] * delta) * 100) / 100 },
      })).filter(point => Date.parse(point.at) >= Date.parse(url.searchParams.get('from')!));
      return json({ points, truncated: false });
    }
    if (path.endsWith('/board')) return json({ backlog: [], preparation: [], orchestratorPrep: [], ready: [],
      progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [],
      escalated: [], completed: [], archive: [], gitStateAt: null, stale: false });
    return json([]);
  });
  await stubMockedStudioSession(page, { auth: false, projects: false });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`Departments shows project health and opens figure history on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const requests: URL[] = [];
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await mockStudio(page, requests);
    await page.goto('/#/workspace/team/departments', { waitUntil: 'domcontentloaded' });
    await expect(page).toHaveURL(/#\/workspace\/team\/departments$/);
    const overview = page.getByTestId('departments-view');
    await expect(overview.getByRole('heading', { level: 2 })).toHaveText(['Studio', 'Runner fleet']);
    const qualityRow = overview.getByRole('button', { name: /^Quality/ });
    await expect(qualityRow).toContainText('good');
    await expect(qualityRow).toContainText('Gate pass rate');
    await expect(qualityRow).toContainText('↑');
    await expect(qualityRow).toContainText('Self-set');
    await expect(overview.getByRole('button', { name: /^Cost/ })).toContainText('watch');
    const reliability = overview.getByRole('button', { name: /^Reliability/ });
    await expect(reliability).toContainText('bad');
    await expect(reliability).toContainText('Alarm');
    const stub = overview.getByRole('button', { name: /^Documentation/ });
    await expect(stub).toContainText('No report yet');
    await stub.click();
    await expect(overview.getByRole('region', { name: 'Documentation report details' })).toContainText('Workspace quota warning');
    await stub.click();

    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
      await page.getByTestId('team-member-page').getByRole('heading', { name: 'Departments', level: 1, exact: true }).scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, `departments-${device}-${theme}.png`) });
      if (device === 'phone') {
        const height = Math.ceil((await overview.boundingBox())!.height) + 230;
        await page.setViewportSize({ width: viewport.width, height });
        await overview.screenshot({ path: join(resultDir, `departments-overview-phone-${theme}.png`) });
        await page.setViewportSize(viewport);
      }
      await qualityRow.click();
      const report = overview.getByRole('region', { name: 'Quality report details' });
      await expect(report).toContainText('Gate pass rate rose and review churn fell.');
      await expect(report.getByRole('button', { name: '90 days' })).toHaveAttribute('aria-pressed', 'true');
      await expect(report.getByRole('img')).toHaveCount(5);
      expect(await overview.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
      if (device === 'phone') {
        const height = Math.ceil((await report.boundingBox())!.height) + 180;
        await page.setViewportSize({ width: viewport.width, height });
      }
      await report.screenshot({ path: join(resultDir, `departments-report-${device}-${theme}.png`) });
      await page.setViewportSize(viewport);
      await qualityRow.click();
    }
    await qualityRow.click();
    const report = overview.getByRole('region', { name: 'Quality report details' });
    await report.getByRole('button', { name: '30 days' }).click();
    await expect(report.getByRole('img', { name: 'Gate pass rate in % over 30 days' })).toBeVisible();
    const lastRequests = requests.slice(-5);
    expect(lastRequests).toHaveLength(5);
    for (const request of lastRequests) {
      expect((Date.parse(request.searchParams.get('to')!) - Date.parse(request.searchParams.get('from')!)) / dayMs).toBe(30);
    }
    await expect(page.getByRole('alertdialog', { name: 'Unexpected application error' })).toHaveCount(0);
    expect(errors).toEqual([]);
  });
}

import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type {
  TeamEvaluation, TeamEvaluationCell, TeamFigureDefinition, TeamFigurePoint,
} from '../../src/app/features/team-member-team/team-evaluation.model';
import { setTheme } from '../helpers/theme';

const resultDir = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'team-evaluation');
const date = '2026-12-01T06:00:00Z';
const workspaceId = 'ws-evaluation';
const projects = ['Studio', 'Runner fleet'].map((displayName, index) => ({
  id: `PROJ-00${index + 1}`, displayName, workspaceId, sourceType: 'local-folder', shortCode: index ? 'FLT' : 'AGT',
  sortOrder: index, color: null, archived: false, urls: [], createdAt: date,
  storageLocation: `/tmp/evaluation-project-${index}`, repositoryPath: null, rootPath: null, repositoryUrl: null,
  cliDefault: null, modelDefault: null,
}));

const definitions: TeamFigureDefinition[] = [
  ['q1-effect-p50', 'Q1', 'Time until a decision takes effect, p50', 'hours', true],
  ['q1-effect-p90', 'Q1', 'Time until a decision takes effect, p90', 'hours', true],
  ['q2-overrides', 'Q2', 'Overridden by the owner', 'per 100 decisions', true],
  ['q3-disagreement', 'Q3', 'First and second opinion disagree', 'per 100 with a second opinion', true],
  ['q4-escalated-upward', 'Q4', 'Escalated upward', 'per 100 decisions', true],
  ['q4-escalated-to-owner', 'Q4', 'Escalated to the owner', 'per 100 decisions', true],
  ['q5-cost', 'Q5', 'Cost per decision', 'USD', true],
  ['q6-follow-up-cost', 'Q6', 'Follow-up cost per decision', 'USD', true],
  ['q7-later-errors', 'Q7', 'Later reverted or follow-up errors', 'per 100 decisions', true],
  ['q8-skipped-checks', 'Q8', 'Checks skipped because of errors', 'per 100 decisions', true],
  ['q9-department-status', 'Q9', 'Department status', '0 bad, 1 watch, 2 good', false],
].map(([id, code, label, unit, lowerIsBetter]) => ({ id, code, label, unit, lowerIsBetter }) as TeamFigureDefinition);

function cells(values: (number | null)[], basis: number): TeamEvaluationCell[] {
  return definitions.map((definition, index) => ({
    figure: definition.id, value: values[index], basis, previousValue: null, direction: null,
  }));
}

const versionValues: Record<string, (number | null)[]> = {
  a1f0c3e: [6.5, 30.2, 22.4, 18.2, 12.1, 9.3, 0.42, 1.18, 27.6, 3.4, 1],
  b72d9e4: [3.1, 14.8, 9.5, 11.7, 8.6, 4.8, 0.37, 0.96, 12.4, 1.2, 2],
  c58aa01: [2.4, 11.6, 6.2, 12.9, 6.3, 3.1, 0.39, 0.71, 8.5, 0, 2],
};
const decisions: Record<string, number> = { a1f0c3e: 58, b72d9e4: 74, c58aa01: 32 };
const series: TeamFigurePoint[] = Object.entries(versionValues).flatMap(([version, values], versionIndex) =>
  [0, 1, 2, 3].flatMap(week => definitions.map((definition, index) => ({
    figure: definition.id, team: `${workspaceId}:PROJ-001`, version,
    week: new Date(Date.UTC(2026, 9, 5 + versionIndex * 28 + week * 7)).toISOString().slice(0, 10),
    value: values[index] === null ? null : Math.round(values[index]! * (1.15 - week * 0.08) * 10) / 10, basis: 12 + week,
  }))));

const evaluation: TeamEvaluation = {
  teamId: `${workspaceId}:PROJ-001`, workspaceId, projectId: 'PROJ-001', name: 'Studio',
  templateName: 'Delivery team', templateVersion: 3, definitions,
  versions: Object.keys(versionValues).map((version, index) => ({
    version, number: index + 2, keptAtUtc: date, current: index === 2, decisions: decisions[version],
    figures: cells(versionValues[version], decisions[version]),
  })),
  decisionsWithoutTeamVersion: 213,
  sameTemplate: [
    { projectId: 'PROJ-001', name: 'Studio', teamId: `${workspaceId}:PROJ-001`, templateVersion: 3, version: 'c58aa01',
      versionNumber: 4, decisions: 32, figures: cells(versionValues.c58aa01, 32), self: true },
    { projectId: 'PROJ-002', name: 'Runner fleet', teamId: `${workspaceId}:PROJ-002`, templateVersion: 3, version: 'd03be77',
      versionNumber: 2, decisions: 41, figures: cells([4.8, 20.5, 15.1, 14.4, 9.8, 6.6, 0.51, 1.33, 17.1, 2.4, 1], 41), self: false },
  ],
  series,
  assessments: [{
    team: `${workspaceId}:PROJ-001`, month: '2026-11', status: 'good',
    statusReason: 'Overrides stay at 6.2 and later errors at 8.5 per 100 decisions',
    figures: [
      { figure: 'decisions', label: 'Team decisions', unit: 'decisions', value: 61, previousValue: 54, direction: 'up' },
      { figure: 'q2-overrides', label: 'Q2 Overridden by the owner', unit: 'per 100 decisions', value: 6.2, previousValue: 9.5, direction: 'better' },
      { figure: 'q7-later-errors', label: 'Q7 Later reverted or follow-up errors', unit: 'per 100 decisions', value: 8.5, previousValue: 12.4, direction: 'better' },
      { figure: 'q1-effect-p50', label: 'Q1 Time until a decision takes effect, p50', unit: 'hours', value: 2.4, previousValue: 3.1, direction: 'better' },
      { figure: 'q5-cost', label: 'Q5 Cost per decision', unit: 'USD', value: 0.39, previousValue: 0.37, direction: 'worse' },
    ],
    recommendation: 'Save version 4 as template.', version: 'c58aa01', versionNumber: 4,
    authorInstanceId: 'prs_organisation', writtenAtUtc: date,
    // AGT-4980: the section "Changes this month".
    changes: {
      total: 4,
      kinds: [{ id: 'team-member', label: 'team member settings', count: 2 }, { id: 'prompt', label: 'prompt', count: 1 },
        { id: 'team', label: 'team', count: 1 }],
      outcomes: [{ id: 'better', label: 'Better', count: 1 }, { id: 'worse', label: 'Worse', count: 1 },
        { id: 'measuring', label: 'Measuring', count: 2 }],
      openReverts: [{ decisionId: 'DEC-AGT-412', question: 'Revert: Change team member settings prs_quality',
        changeDecisionId: 'DEC-INST-88', addresseeKind: 'owner', addressee: 'human:owner' }],
      notes: { available: true, written: 9, members: 3, kinds: [{ id: 'lesson', label: 'lesson', count: 6 },
        { id: 'observation', label: 'observation', count: 3 }], summary: '3 of 5 team members wrote 9 notes, most of kind lesson.' },
    },
  }],
  ledgerAvailable: true,
  computedAtUtc: '2026-12-13T09:00:00Z',
};

async function mockStudio(page: Page): Promise<void> {
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'evaluation-fixture', connectionToken: 'evaluation-fixture',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname;
    const json = (payload: unknown) => route.fulfill({ json: payload });
    if (path.endsWith('/auth/status')) return json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
    if (path === '/api/v1/workspaces' || path === '/api/workspaces') {
      return json([{ id: workspaceId, displayName: 'Product engineering', isDefault: true, color: null, sortOrder: 0, createdAt: date, projects }]);
    }
    if (path === '/api/v1/projects') return json(projects);
    if (path === '/api/usage/cockpit') return json({ workspaceId, clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at: date, sessions: [] });
    if (path === '/api/magazine/owner-notifications') return json({ notices: [] });
    if (path.endsWith('/quota/admission')) return json({ workspaceId, projects: [],
      workspace: { status: 'ok', reason: null, overrideActive: false, codingAllowed: true, hostingAllowed: true } });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path.endsWith('/cli/quota')) return json({ at: date, ttlSeconds: 600, snapshots: [] });
    if (path === '/api/projects/PROJ-001/team/evaluation') return json(evaluation);
    if (path.endsWith('/board')) return json({ backlog: [], preparation: [], orchestratorPrep: [], ready: [],
      progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [],
      escalated: [], completed: [], archive: [], gitStateAt: null, stale: false });
    return json([]);
  });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`Team evaluation compares two team versions on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await mockStudio(page);
    await page.goto(`/#/workspace/team/${encodeURIComponent('evaluation:PROJ-001')}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('team-evaluation');
    await expect(view.getByRole('heading', { name: 'Team evaluation', level: 1 })).toBeVisible();
    await expect(view.getByTestId('unattributed-decisions')).toHaveText('213');
    await expect(view.getByLabel('Team version')).toHaveValue('c58aa01');
    await expect(view.getByLabel('Compare against')).toHaveValue('b72d9e4');
    await expect(view.getByTestId('version-tally')).toHaveText(/Version 4 is better in 8 and worse in 2 figures than Version 3\./);
    const comparison = view.getByTestId('version-comparison');
    await expect(comparison.getByRole('row', { name: /Q2 Overridden by the owner/ })).toContainText('Better');
    await expect(comparison.getByRole('row', { name: /Q3 First and second opinion disagree/ })).toContainText('Worse');
    await expect(comparison.getByRole('row', { name: /Q9 Department status/ })).toContainText('Same');
    await expect(view.getByTestId('project-comparison').getByRole('row')).toHaveCount(3);
    await expect(view.getByRole('complementary', { name: 'Organisation assessment' })).toContainText('Save version 4 as template.');
    const changes = view.getByTestId('month-changes');
    await expect(changes.getByRole('heading', { name: 'Changes this month' })).toBeVisible();
    await expect(changes).toContainText('Outcomes: Better 1, Worse 1, Measuring 2');
    await expect(changes.getByRole('link', { name: 'Revert: Change team member settings prs_quality' })).toBeVisible();
    await expect(changes).toContainText('3 of 5 team members wrote 9 notes');
    expect(await view.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);

    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
      await page.mouse.move(0, 0);
      await view.evaluate(element => element.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: join(resultDir, `team-evaluation-${device}-${theme}.png`), animations: 'disabled' });
      await view.getByTestId('project-comparison').scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, `team-evaluation-${device}-${theme}-weekly-projects.png`), animations: 'disabled' });
      await changes.scrollIntoViewIfNeeded();
      await view.getByRole('complementary', { name: 'Organisation assessment' })
        .screenshot({ path: join(resultDir, `changes-this-month-${device}-${theme}.png`), animations: 'disabled' });
    }
    await view.getByLabel('Compare against').selectOption('a1f0c3e');
    await expect(view.getByTestId('version-tally')).toHaveText(/than Version 2\./);
    await expect(page.getByRole('alertdialog', { name: 'Unexpected application error' })).toHaveCount(0);
    expect(errors).toEqual([]);
  });
}

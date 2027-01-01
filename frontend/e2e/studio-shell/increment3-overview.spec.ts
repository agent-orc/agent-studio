import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { RegistryWorkspaceListItem } from '../../src/app/models/task.model';
import { setTheme } from '../helpers/theme';

const DAY_MS = 86_400_000;
const COMMIT = 'feca38ab690deadbc5ff5e76d0d44fa744a9d322';
const DEPLOYED_AT = '2026-12-14T09:30:00Z';
const NEXT_RUN = '2026-12-15T07:00:00Z';

function change(id: number, daysAgo: number, effect?: 'measuring' | 'still-measuring' | 'closed') {
  return {
    decisionId: 'DEC-AGT-' + id,
    question: 'Change report schedule ' + id,
    kind: 'change',
    actorKind: 'owner',
    actor: 'human:owner',
    atUtc: new Date(Date.now() - daysAgo * DAY_MS).toISOString(),
    change: { objectKind: 'team-member' },
    effect: effect ? { state: effect, afterEndUtc: NEXT_RUN, afterRuns: 3, outcome: null } : null,
  };
}

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', video: 'off', trace: 'off' });

test('Overview shows open change windows, department reports and the live deployment', async ({ page, request }, testInfo) => {
  test.skip(process.env.PW_PREBUILT !== '1' || process.env.PW_E2E_PROFILE !== 'demo',
    'Requires the isolated demo workspace seeded by npm run e2e for Increment 3 specs.');
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));

  const response = await request.get('/api/workspaces');
  expect(response.ok()).toBe(true);
  const workspaces: RegistryWorkspaceListItem[] = await response.json();
  const workspace = workspaces.find(item => item.projects.some(project => project.displayName === 'Demo App'))!;
  const demo = workspace.projects.find(project => project.displayName === 'Demo App')!;
  const department = (name: string, report: object | null, nextWake: object | null = { atUtc: NEXT_RUN, cause: 'base-rhythm' }) => ({
    name, projectId: demo.id, instanceId: 'prs_' + name.toLowerCase(), report, nextWake, stubReason: null, lastRunAtUtc: DEPLOYED_AT,
  });
  const report = (status: 'good' | 'watch' | 'bad', figures: [string, number, string][]) => ({
    id: 'report-' + status, teamMemberId: 'quality', publishedAtUtc: DEPLOYED_AT, state: 'published',
    reason: 'completed', template: 'department-v1', status,
    figures: figures.map(([name, value, unit]) => ({ name, value, unit, source: 'weekly-summary', trend: null })),
    openItems: [], sourcesRead: [], sourcesMissing: [], tokensUsed: 0,
  });
  const rows = [
    department('Quality', report('bad', [['Open bugs', 14, 'cards'], ['Flaky tests', 6, 'tests'], ['Regressions', 2, 'cards']])),
    department('Delivery flow', report('watch', [['Escalated', 2, 'cards'], ['Waiting for acceptance', 4, 'cards'], ['Oldest escalation', 12, 'days']])),
    department('Cost', report('good', [['Weekly spend', 231, 'USD'], ['Cost per card', 6.42, 'USD'], ['Budget used', 84, '%']])),
    department('Review', report('good', [['Review rounds', 1.4, 'per card'], ['Overridden verdicts', 2, '%'], ['Gate failures', 2, 'runs']])),
    department('Organisation', null, null),
  ];

  await page.route('**/api/workspaces/*/team-members/departments', route => route.fulfill({
    json: new URL(route.request().url()).pathname.split('/')[3] === workspace.id ? rows : [],
  }));
  await page.route('**/api/decision-records/changes?*', route => {
    const days = Number(new URL(route.request().url()).searchParams.get('days') ?? 90);
    return route.fulfill({ json: [
      change(4, 1, 'closed'), change(3, 2), change(2, 5, 'measuring'), ...(days > 75 ? [change(1, 75, 'still-measuring')] : []),
    ] });
  });
  await page.route('**/api/deploy/matrix', route => route.fulfill({ json: {
    environmentKinds: [], projects: [{ projectId: demo.id, statuses: [], tenantStatuses: [], installation: {
      version: '2.42.0', commit: COMMIT, sinceUtc: DEPLOYED_AT, timeBasis: 'deploy',
    } }],
  } }));

  await page.goto('/#/overview');
  const changes = page.getByTestId('work-tile-changes');
  await expect(changes).toContainText('Changes in their window');
  await expect(changes.getByText('2', { exact: true })).toBeVisible();
  await expect(changes).toContainText('Open measurement windows');
  const recent = page.getByTestId('work-overview-changes');
  await expect(recent.getByRole('link', { name: 'Change report schedule 4' })).toBeVisible();
  await expect(recent.getByRole('link', { name: 'Change report schedule 1' })).toHaveCount(0);
  const departments = page.getByTestId('work-tile-departments');
  await expect(departments).toContainText('2 / 5 good');
  await expect(departments).toContainText('Bad 1');
  const reports = page.getByRole('region', { name: 'Is everything all right?' });
  const table = reports.getByRole('table');
  await expect(table.getByRole('columnheader')).toHaveText(['Department', 'Status', 'Key figures', 'Next run (UTC)']);
  await expect(table.getByRole('row')).toHaveCount(6);
  const quality = table.getByRole('row', { name: /Quality/ });
  await expect(quality).toContainText('Demo App');
  await expect(quality.getByRole('cell', { name: 'Bad', exact: true })).toBeVisible();
  await expect(quality).toContainText('Open bugs 14 cards');
  await expect(quality.locator('time')).toHaveAttribute('datetime', NEXT_RUN);
  const pending = table.getByRole('row', { name: /Organisation/ });
  await expect(pending).toContainText('No report yet');
  await expect(pending).toContainText('Unscheduled');
  const open = page.getByTestId('work-overview-open');
  const deploy = open.getByTestId('work-overview-deploy');
  await expect(deploy.getByText('Live', { exact: true })).toBeVisible();
  await expect(deploy).toContainText('Deploy 2.42.0');
  await expect(deploy).toContainText('feca38ab6');
  await expect(deploy.locator('time')).toHaveAttribute('datetime', DEPLOYED_AT);
  await expect(page.getByTestId('work-overview-running')).toBeVisible();
  await expect(page.getByTestId('work-overview-completed')).toBeVisible();

  const results = process.env.JOB_RESULTS_DIR ?? testInfo.outputPath('overview');
  mkdirSync(results, { recursive: true });
  await page.evaluate(() => document.fonts.ready);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
    await page.screenshot({ path: join(results, 'overview-' + theme + '.png'), animations: 'disabled' });
  }

  await reports.getByRole('link', { name: 'All reports' }).click();
  await expect(page).toHaveURL(/#\/workspace\/team\/departments$/);
  await expect(page.getByTestId('departments-view').getByRole('button', { name: /^Quality/ })).toBeVisible();
  await page.getByTestId('studio-nav-overview').click();
  await expect(departments).toBeVisible();
  await departments.click();
  await expect(page.getByTestId('departments-view')).toBeVisible();
  await page.getByTestId('studio-nav-overview').click();
  await changes.click();
  await expect(page).toHaveURL(/#\/decisions\/changes$/);
  await expect(page.getByTestId('decision-changes')).toBeVisible();
  expect(pageErrors).toEqual([]);
});

import { expect, test, type Page, type Route } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/** The table "Speed of the pages" in Operations > Insights (AGT-5639). Fully mocked: only the frontend runs. */
const RESULTS_DIR = path.join(process.env.JOB_RESULTS_DIR ?? path.resolve(__dirname, '..', '..', 'playwright-screenshots'), 'insights');

const deploy = { id: 'Deploy 100', version: 'v0.9.6', commit: 'b'.repeat(40), completedAtUtc: '2026-12-28T09:00:00Z' };
const previousDeploy = { ...deploy, id: 'Deploy 99', version: 'v0.9.5', completedAtUtc: '2026-12-27T09:00:00Z' };

function metric(id: string, unit: string, limit: number, value: number | null, previous: number | null) {
  return { id, unit, limit, value, previous, change: value === null || previous === null ? null : value - previous, over: value !== null && value > limit };
}

function speedRow(id: string, title: string, route: string | null, now: number[] | null, before: number[] | null, reason: string | null = null) {
  const metrics = [
    metric('readable', 's', 2, now?.[0] ?? null, before?.[0] ?? null),
    metric('idle-main-thread', 's', 0.5, now?.[1] ?? null, before?.[1] ?? null),
    metric('data', 'MB', 5, now?.[2] ?? null, before?.[2] ?? null),
  ];
  return { id, title, route, reason, metrics, values: null, previousDeploy: before && previousDeploy,
    state: !now ? 'not-measured' : metrics.some(item => item.over) ? 'over' : 'within' };
}

const speed = {
  setUp: true, deploy, measuredAtUtc: '2026-12-28T09:06:00Z', notice: null,
  pages: [
    speedRow('overview', 'Overview', '#/overview', [1.42, 0.12, 2.31], [1.5, 0.12, 2.3]),
    speedRow('board', 'Board', '#/projects/PROJ-002/board', [2.64, 0.31, 6.42], [1.82, 0.29, 4.87]),
    speedRow('running-card', 'Running card', null, null, [1.9, 0.44, 3.1], 'No card was running.'),
    speedRow('finished-card', 'Finished card', '#/tasks/AGT-1', [1.71, 0.09, 2.9], [1.7, 0.1, 2.9]),
    speedRow('team', 'Team', '#/workspace/team', [1.33, 0.82, 1.94], [1.4, 0.8, 1.9]),
    speedRow('decisions', 'Decisions', '#/decisions/needs', [1.05, 0.06, 1.2], [1.05, 0.06, 1.2]),
    speedRow('project-settings', 'Project settings', '#/projects/PROJ-002/settings', [1.12, 0.05, 1.4], [1.3, 0.05, 1.41]),
    speedRow('phone-today', 'Today on the phone', '#/m/today', [1.61, 0.08, 1.7], null),
  ],
};

/** Two finished cards, so the view above the table looks as on a used installation. */
function journeys() {
  const task = (key: string, coding: number, review: number) => ({
    taskId: key.toLowerCase(), taskKey: key, title: `${key} mocked delivery`, terminalState: '6-completed', watchPath: '',
    createdAt: '2026-12-26T08:00:00Z', firstClaimedAt: null, completedAt: '2026-12-27T08:00:00Z', completionSource: 'ledger',
    stages: { preparation: 0, queueWait: 600, coding, reviewWait: 300, testGate: 900, reviewOther: 0, integration: 120, humanReview: review, unattributed: 0 },
    reviewRunSeconds: 1020, leadTimeSeconds: 1920 + coding + review, cycleTimeSeconds: 1320 + coding + review, codingRuns: 1, reviewRounds: 1,
    bounceRounds: 0, integrationAttempts: 1, integrationOutcome: 'Merged', integrationStage: null, dataGaps: [], backwardTransitions: 0,
    transitions: [], model: 'fixture-model',
  });
  return { project: 'Fixture Project', projectId: 'PROJ-001', shortCode: 'FIX', window: '7d', capturedAt: deploy.completedAtUtc, since: null,
    coverage: { tasksInWindow: 2 }, aggregates: [], integrationOutcomes: [], transitions: {}, tasks: [task('FIX-1', 3600, 7200), task('FIX-2', 5400, 1800)] };
}

async function json(route: Route, body: unknown, status = 200): Promise<void> {
  await route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

async function openInsights(page: Page, width: number, theme: Theme): Promise<void> {
  await page.setViewportSize({ width, height: width < 768 ? 844 : 900 });
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { workspaces: true });
  await page.route('**/api/usage/cockpit**', route => json(route, {}, 503));
  await page.route('**/api/cli/quota**', route => json(route, { at: deploy.completedAtUtc, ttlSeconds: 600, snapshots: [] }));
  await page.route(/\/api\/projects\/[^/]+\/cycle-time(?:\?|$)/, route => json(route, journeys()));
  await page.route(/\/api\/v1\/studio\/runner\/status(?:\?|$)/, route => json(route, { projects: {} }));
  await page.route(/\/api\/projects\/[^/]+\/milestones(?:\?|$)/, route => json(route, {}, 503));
  await page.route('**/api/diagnostics/page-speed', route => json(route, speed));
  await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
  await page.goto('/#/insights');
  await setTheme(page, theme);
  await expect(page.getByTestId('workspace-journeys')).toBeVisible();
}

for (const width of [1440, 390]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`Insights at ${width} px in ${theme}`, async ({ page }) => {
      await openInsights(page, width, theme);
      const section = page.getByTestId('page-speed');
      await expect(section.getByTestId('page-speed-row')).toHaveCount(8);
      const board = section.getByTestId('page-speed-row').nth(1);
      await expect(board).toContainText('Over limit');
      await expect(board.getByTestId('page-speed-state').locator('svg')).toBeVisible();
      await expect(section.getByTestId('page-speed-row').nth(2)).toContainText('No card was running.');
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
      // Nothing on the way from a cell to the page is wider than its box, so nothing is cut or needs sideways scrolling.
      expect(await section.evaluate(element => {
        const wide = [...element.querySelectorAll<HTMLElement>('td, th, table')].filter(cell => cell.scrollWidth > cell.clientWidth + 1);
        for (let box: HTMLElement | null = element as HTMLElement; box; box = box.parentElement) if (box.scrollWidth > box.clientWidth + 1) wide.push(box);
        return wide.map(box => `${box.tagName} ${box.className} ${box.textContent?.trim().slice(0, 40)}`);
      })).toEqual([]);
      await section.evaluate(element => element.scrollIntoView({ block: 'end' }));
      fs.mkdirSync(RESULTS_DIR, { recursive: true });
      await page.screenshot({ path: path.join(RESULTS_DIR, `after-${width}-${theme}.png`), animations: 'disabled' });
    });
  }
}

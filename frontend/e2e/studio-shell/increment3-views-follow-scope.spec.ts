import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import type { RegistryProjectSummary } from '../../src/app/models/task.model';
import type { GoalList, GoalView } from '../../src/app/models/project-goals.model';
import type { TaskCycleTimeRow } from '../../src/app/features/project-cycle-time/models/project-cycle-time.model';
import { openSidebarItem } from '../helpers/studio-nav';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5116: with All projects chosen, Goals, Insights, Wiki and Progress &
 * Story open their workspace-wide form with a Project filter instead of the
 * first project, and the Insights journeys carry Project and Model filters.
 * The per-project reads are answered from fixtures, so the regions hold data
 * on the demo stack's two projects. Each view is captured at 1440x900 in both
 * themes next to the Increment 3 prototype route.
 */
const APP = 'Demo App';
const PLATFORM = 'Demo Platform';
const PROTOTYPE = resolve(__dirname, '../../../docs/design/prototype-inc3/index.html');

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(240_000);

function goal(key: string, type: GoalView['type'], state: GoalView['state'], title: string): GoalView {
  return {
    key, type, title, state, owner: 'steering', ownerName: 'Morgan (Lead)',
    responsible: { handle: '@morgan', name: 'Morgan (Lead)', role: 'steering', filled: true, instanceId: 'prs_morgan' }, contributors: [], measure: type === 'outcome' ? 'Median lead time' : null,
    targetDate: null, health: state === 'active' ? 'on-track' : null, heldAs: null,
    check: type === 'guardrail' ? { what: 'Escalated cards per week', frequency: 'weekly' } : null,
    threshold: null, consequence: null, reviewDate: null, rank: type === 'guardrail' ? 1 : null, hardLimit: false, continuesOutcome: null,
    history: [], lastStateChange: null, documents: [], path: `goals/${key}.md`, revision: '1',
  };
}

const GOALS: Readonly<Record<string, GoalView[]>> = {
  [APP]: [
    goal('APP-G1', 'guardrail', 'healthy', 'Keep escalations under two per week'),
    goal('APP-G2', 'outcome', 'active', 'Cut the median lead time to one day'),
  ],
  [PLATFORM]: [goal('PLA-G1', 'outcome', 'proposed', 'Deploy every accepted card within an hour')],
};

const STAGES = { preparation: 120, queueWait: 900, coding: 2400, reviewWait: 600, testGate: 480, reviewOther: 300, integration: 120, humanReview: 3600, unattributed: 0 };

function journey(key: string, model: string, scale: number): TaskCycleTimeRow {
  const stages = Object.fromEntries(Object.entries(STAGES).map(([stage, seconds]) => [stage, Math.round(seconds * scale)])) as TaskCycleTimeRow['stages'];
  const lead = Object.values(stages!).reduce((sum, seconds) => sum + seconds, 0);
  return {
    taskId: key.toLowerCase(), taskKey: key, title: `Card ${key}`, terminalState: '6-completed', watchPath: '', createdAt: '2026-12-12T08:00:00Z',
    firstClaimedAt: '2026-12-12T08:05:00Z', completedAt: '2026-12-14T10:00:00Z', completionSource: 'ledger', stages, reviewRunSeconds: 780,
    leadTimeSeconds: lead, cycleTimeSeconds: lead - 300, codingRuns: 1, reviewRounds: 1, bounceRounds: 0, integrationAttempts: 1,
    integrationOutcome: 'Merged', integrationStage: 'pre-human-review', dataGaps: [], backwardTransitions: 0, transitions: [], model,
  };
}

const JOURNEYS: Readonly<Record<string, TaskCycleTimeRow[]>> = {
  [APP]: [journey('APP-11', 'claude-opus-5-5', 1), journey('APP-12', 'claude-sonnet-5-5', 0.6), journey('APP-13', 'claude-opus-5-5', 1.8)],
  [PLATFORM]: [journey('PLA-4', 'claude-sonnet-5-5', 0.8), journey('PLA-5', 'claude-sonnet-5-5', 1.3)],
};

const EDITS: Readonly<Record<string, { relPath: string; title: string; at: string }[]>> = {
  [APP]: [
    { relPath: 'architecture/overview.md', title: 'Architecture overview', at: '2026-12-15T09:10:00Z' },
    { relPath: 'start/README.md', title: 'Start here', at: '2026-12-12T14:00:00Z' },
  ],
  [PLATFORM]: [{ relPath: 'operations/runbook.md', title: 'Deploy runbook', at: '2026-12-14T16:30:00Z' }],
};

/** Answer the per-project goal, cycle-time and wiki reads of both demo projects from the fixtures above. */
async function routeProjectReads(page: Page): Promise<void> {
  const response = await page.request.get('/api/v1/projects');
  expect(response.ok()).toBe(true);
  const projects = await response.json() as RegistryProjectSummary[];
  const nameOf = (segment: string): string | null => {
    const key = decodeURIComponent(segment).toLowerCase();
    return projects.find(project => [project.id, project.displayName, project.shortCode].some(value => value?.toLowerCase() === key))?.displayName ?? null;
  };
  await page.route(url => /^\/api\/projects\/[^/]+\/goals$/.test(url.pathname), async route => {
    const name = nameOf(new URL(route.request().url()).pathname.split('/')[3]);
    if (route.request().method() !== 'GET' || !name) return route.fallback();
    const items = GOALS[name] ?? [];
    return route.fulfill({ json: { projectName: name, folder: 'goals', count: items.length, items, invalid: [] } satisfies GoalList });
  });
  await page.route(url => /^\/api\/projects\/[^/]+\/cycle-time$/.test(url.pathname), async route => {
    const name = nameOf(new URL(route.request().url()).pathname.split('/')[3]);
    if (!name) return route.fallback();
    const upstream = await route.fetch();
    const body = upstream.ok() ? await upstream.json() : {};
    const tasks = JOURNEYS[name] ?? [];
    return route.fulfill({ json: { ...body, project: name, tasks, coverage: { ...(body.coverage ?? {}), tasksInWindow: tasks.length } } });
  });
  await page.route(url => /^\/api\/projects\/[^/]+\/wiki\/recent$/.test(url.pathname), async route => {
    const name = nameOf(new URL(route.request().url()).pathname.split('/')[3]);
    if (!name) return route.fallback();
    const edits = (EDITS[name] ?? []).map(edit => ({
      relPath: edit.relPath, title: edit.title, author: 'Mara', authorDateUtc: edit.at, sha: `${edit.relPath}-sha`, shortSha: 'a1b2c3d',
      subject: `docs: update ${edit.title.toLowerCase()}`,
    }));
    return route.fulfill({ json: { projectName: name, baseDir: 'docs', exists: true, edits } });
  });
}

async function openAllProjects(page: Page): Promise<void> {
  await page.goto('/#/board');
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
}

const texts = (page: Page, testId: string) => page.getByTestId(testId).allInnerTexts();
const journeyCount = (page: Page) => page.getByTestId('journey-kpis').locator('.studio-metric__value').first();

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_E2E_PROFILE'] !== 'demo', 'Uses the two projects of the isolated demo stack.');
  await routeProjectReads(page);
});

test('Goals with All projects lists the goals of every project with a Project filter', async ({ page }) => {
  await openAllProjects(page);
  await openSidebarItem(page, 'goals');
  await expect(page.getByTestId('workspace-goals')).toBeVisible({ timeout: 30_000 });
  await expect.poll(() => new URL(page.url()).hash).toBe('#/workspace/team/goals');
  await expect(page.getByTestId('studio-nav-goals')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('studio-nav-count-goals')).toHaveText('3');

  await expect(page.getByTestId('workspace-goal-row')).toHaveCount(3);
  expect(await texts(page, 'workspace-goal-project')).toEqual([APP, APP, PLATFORM]);
  await expect(page.getByTestId('workspace-goal-inspector')).toContainText('Keep escalations under two per week');

  const filter = page.getByTestId('workspace-goals-project-filter');
  await filter.selectOption({ label: PLATFORM });
  await expect(page.getByTestId('workspace-goal-row')).toHaveCount(1);
  await expect(page.getByTestId('workspace-goal-inspector')).toContainText('Deploy every accepted card within an hour');
  await filter.selectOption({ label: 'All projects' });
  await expect(page.getByTestId('workspace-goal-row')).toHaveCount(3);

  // The chosen goal opens on its project's Goals page.
  await page.getByTestId('workspace-goal-row').nth(1).getByRole('button').click();
  await expect(page.getByTestId('workspace-goal-inspector')).toContainText('Cut the median lead time to one day');
  await page.getByTestId('workspace-goal-open').click();
  await expect(page.getByTestId('goals-page')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('goals-project')).toHaveText(APP);
});

test('Insights with All projects shows every journey with Project and Model filters', async ({ page }) => {
  await openAllProjects(page);
  await openSidebarItem(page, 'insights');
  await expect(page.getByTestId('workspace-journeys')).toBeVisible({ timeout: 30_000 });
  await expect.poll(() => new URL(page.url()).hash).toBe('#/insights');
  await expect(page.getByTestId('studio-nav-insights')).toHaveAttribute('aria-current', 'page');

  const filters = page.getByTestId('journey-filters');
  for (const label of ['Project', 'Model', 'Metric', 'Path', 'Change date (UTC)']) await expect(filters).toContainText(label);
  await expect(journeyCount(page)).toHaveText('5');
  await expect(page.getByTestId('journey-ribbon')).toBeVisible();
  await expect(page.getByTestId('journey-distribution')).toBeVisible();
  await expect(page.getByTestId('workspace-journeys-project')).toHaveCount(2);

  await page.getByTestId('journey-project-filter').selectOption(APP);
  await expect(journeyCount(page)).toHaveText('3');
  await page.getByTestId('journey-model-filter').selectOption('claude-opus-5-5');
  await expect(journeyCount(page)).toHaveText('2');
  await page.getByTestId('journey-project-filter').selectOption('');
  await page.getByTestId('journey-model-filter').selectOption('claude-sonnet-5-5');
  await expect(journeyCount(page)).toHaveText('3');

  // A project's own Insights open from the project table.
  await page.locator(`[data-testid="workspace-journeys-open-project"][data-project="${PLATFORM}"]`).click();
  await expect(page.getByTestId('project-cycle-time-panel')).toBeVisible({ timeout: 30_000 });
  await expect(journeyCount(page)).toHaveText('2');
});

test('Wiki with All projects lists the changed pages of every project and opens a page in its project', async ({ page }) => {
  await openAllProjects(page);
  await openSidebarItem(page, 'wiki');
  await expect(page.getByTestId('workspace-wiki')).toBeVisible({ timeout: 30_000 });
  await expect.poll(() => new URL(page.url()).hash).toBe('#/wiki');
  await expect(page.getByTestId('studio-nav-wiki')).toHaveAttribute('aria-current', 'page');

  await expect(page.getByTestId('workspace-wiki-page')).toHaveCount(3);
  expect(await texts(page, 'workspace-wiki-page-project')).toEqual([APP, PLATFORM, APP]);
  await expect(page.getByTestId('workspace-wiki-project')).toHaveCount(2);
  await page.getByTestId('workspace-wiki-project-filter').selectOption(PLATFORM);
  await expect(page.getByTestId('workspace-wiki-page')).toHaveCount(1);
  await expect(page.getByTestId('workspace-wiki-project')).toHaveCount(1);

  await page.getByTestId('workspace-wiki-page').getByRole('button').click();
  await expect.poll(() => new URL(page.url()).hash).toMatch(/^#\/projects\/[^/]+\/wiki/);
  await expect(page.getByTestId('studio-nav-wiki')).toHaveAttribute('aria-current', 'page');
});

test('Progress & Story with All projects shows the workspace digest and switches projects with its filter', async ({ page }) => {
  await openAllProjects(page);
  await page.getByTestId('studio-nav-progress').click();
  const view = page.getByTestId('progress-story');
  await expect(view).toHaveAttribute('data-workspace', 'true', { timeout: 30_000 });
  await expect.poll(() => new URL(page.url()).hash).toBe('#/progress');
  await expect(page.getByTestId('progress-meta')).toContainText('2 projects');

  const filter = page.getByTestId('progress-project-filter');
  await filter.selectOption(PLATFORM);
  await expect(view).toHaveAttribute('data-project', PLATFORM);
  await filter.selectOption('');
  await expect(view).toHaveAttribute('data-workspace', 'true');
  await expect.poll(() => new URL(page.url()).hash).toBe('#/progress');
});

test('captures the workspace-wide views beside the prototype in both themes', async ({ page, context }, testInfo) => {
  const results = resolve(process.env['JOB_RESULTS_DIR'] ?? testInfo.outputDir, 'views-follow-scope');
  mkdirSync(results, { recursive: true });
  const prototype = await context.newPage();
  await prototype.setViewportSize({ width: 1440, height: 900 });
  const views = [
    { name: 'goals', hash: '#/workspace/team/goals', ready: 'workspace-goal-row', prototype: '#goals' },
    { name: 'insights', hash: '#/insights', ready: 'journey-distribution', prototype: '#insights/journey' },
    { name: 'wiki', hash: '#/wiki', ready: 'workspace-wiki-page', prototype: '#wiki/folders' },
    { name: 'progress', hash: '#/progress', ready: 'progress-story', prototype: null },
  ] as const;
  await openAllProjects(page);
  for (const view of views) {
    await page.goto(`/${view.hash}`);
    await expect(page.getByTestId(view.ready).first()).toBeVisible({ timeout: 30_000 });
    if (view.prototype) await prototype.goto(pathToFileURL(PROTOTYPE).href + view.prototype);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.evaluate(() => document.fonts.ready);
      await page.mouse.move(10, 880);
      await page.screenshot({ path: resolve(results, `${view.name}-${theme}.png`) });
      if (view.prototype) {
        await prototype.evaluate(value => document.documentElement.setAttribute('data-theme', value), theme);
        await prototype.screenshot({ path: resolve(results, `${view.name}-prototype-${theme}.png`) });
      }
    }
  }
  await prototype.close();
});

import { seedBuilds as seed } from '../helpers/builds-tests-fixture';
import { expect, test, type Page, type Route } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import fixture from '../../../testdata/code-quality.json';
import recorded from '../../../testdata/project-coverage.json';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { mockConnectedHub, stubMockedStudioSession } from '../helpers/mocked-shell';
import { setSettledTheme } from '../helpers/theme';

import {
  improvementCardsFixture,
  lossListFixture,
  missedFaultsFixture,
} from '../../src/app/features/improvements/components/improvements-page/improvements-fixtures';

const PROJECT_NAME = 'Fixture Project';
const RESULTS_DIR =
  process.env.JOB_RESULTS_DIR ??
  path.resolve(__dirname, '..', '..', 'playwright-screenshots', 'code-quality');

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify(body),
  });
}

test.beforeEach(async ({ page }) => {
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  await page.route('**/api/**', (route) => json(route, []));
  await page.route('**/api/integrations/quality-studio/status**', (route) =>
    json(route, { connected: false }),
  );
  await stubMockedStudioSession(page, { workspaces: true });
  await page.route(/\/api\/projects\/[^/]+\/milestones(?:\?|$)/, (route) =>
    json(route, { summary: { unreadCount: 0 }, milestones: [] }),
  );
  await mockConnectedHub(page);
  await page.route(/\/api\/projects\/[^/]+\/improvements\/losses$/, (route) =>
    json(route, lossListFixture()),
  );
  await page.route(/\/api\/projects\/[^/]+\/improvements\/missed-faults$/, (route) =>
    json(route, missedFaultsFixture()),
  );
  await page.route(/\/api\/projects\/[^/]+\/improvements$/, (route) =>
    json(route, improvementCardsFixture()),
  );
  await page.route(/\/api\/projects\/[^/]+\/cycle-time/, (route) =>
    route.fulfill({ status: 503, body: '{}' }),
  );
  await page.route('**/api/usage/cockpit**', (route) =>
    json(route, {
      snapshotVersion: 1,
      workspaceId: 'demo',
      timeZone: 'UTC',
      weekStart: 1,
      generatedAt: '2026-12-29T00:00:00Z',
      calendar: {
        timeZone: 'UTC',
        weekStart: 1,
        dayStartUtc: '',
        dayEndUtc: '',
        weekStartUtc: '',
        weekEndUtc: '',
      },
      clis: [],
      cost: null,
      runs: [],
      slots: [],
      sources: {},
    }),
  );
  await page.route('**/api/watch-paths**', (route) =>
    json(route, [
      { name: PROJECT_NAME, path: '/tmp/fixture-project', rootPath: '/tmp/fixture-project' },
    ]),
  );
  await page.route('**/api/v1/studio/board**', (route) =>
    json(route, {
      backlog: [],
      preparation: [],
      orchestratorPrep: [],
      ready: [],
      progress: [],
      failedPickup: [],
      codeNotComplete: [],
      autoReview: [],
      humanReview: [],
      escalated: [],
      review: [],
      completed: [],
      archive: [],
    }),
  );
  await page.route(/\/api\/v1\/studio\/runner\/status(?:\?|$)/, (route) =>
    json(route, { projects: {} }),
  );
});

test('Navigation evidence', async ({ page }) => {
  await seed(page);
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 950 });
    for (const view of ['improvements', 'builds-tests']) {
      await page.goto('/#/projects/PROJ-001/' + view);
      await expect(page.getByTestId('project-shell-panel-' + view)).toBeVisible();
      if (view === 'improvements') await expect(page.getByTestId('improvements')).toBeVisible();
      if (view === 'builds-tests') await expect(page.getByTestId('last-result')).toBeVisible();
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        await page.screenshot({
          path: path.join(
            RESULTS_DIR,
            view,
            (process.env.QUALITY_BASELINE ? 'before-' : 'after-') + width + '-' + theme + '.png',
          ),
        });
      }
    }
  }
});
const views = ['metrics', 'dependencies', 'rules', 'trend'];
const url = '/#/projects/PROJ-001/';
const features = [
  'Projects',
  'Delivery',
  'Reviews',
  'Runner',
  'Security',
  'Reports',
  'Settings',
  'Tasks',
  'History',
  'Users',
  'Billing',
  'Events',
];
const parts = ['Studio server', 'Interface', 'Runner'];
const counts = (total: number, covered: number) => ({ total, covered, open: total - covered });
// The first file in each part contains all of that part's measured changes.
const changedLines = [counts(32, 0), counts(178, 89), counts(306, 306)];
function source(i: number) {
  const part = parts[i % 3];
  const feature = features[Math.floor(i / 3) % features.length];
  const lines = 80 + ((i * 197) % 694);
  const branches = 12 + ((i * 17) % 101);
  const changes = i % 5 === 0 ? 10 + (i % 39) : i % 10;
  return {
    path: part + '/' + feature + '/Handler' + i + '.cs',
    part,
    feature,
    lines,
    branches,
    changes,
  };
}
const files = Array.from({ length: 6300 }, (_, i) => source(i));
// Handler18 has 156 lines, 15 branches, eight changes, 18 users and no repairs.

function measuredFiles(city: boolean) {
  return files.map(({ path, part, feature }, i) => ({
    path,
    part,
    feature,
    repairs: i % 7 === 0 ? 1 : 0,
    isNew: false,
    counts: {
      lines: city
        ? counts(100, i === 18 || i % 4 === 0 ? 93 : 54)
        : (changedLines[i] ?? counts(240, 190 - (i % parts.length) * 5)),
      branches: counts(32, 20 + (i % parts.length)),
      methods: counts(7, 6),
      changedLines: changedLines[i] ?? null,
    },
  }));
}
function summary(rows: ReturnType<typeof measuredFiles>) {
  const sum = (key: keyof (typeof rows)[number]['counts']) => {
    let total = 0;
    let covered = 0;
    for (const row of rows) {
      const value = row.counts[key];
      if (!value) continue;
      total += value.total;
      covered += value.covered;
    }
    return counts(total, covered);
  };
  return {
    totals: {
      lines: sum('lines'),
      branches: sum('branches'),
      methods: sum('methods'),
      changedLines: sum('changedLines'),
    },
    unmeasuredFiles: 0,
    untestedFiles: rows.filter((row) => row.counts.lines.covered === 0).length,
    below50Files: rows.filter((row) => row.counts.lines.open * 2 > row.counts.lines.total).length,
    atLeast90Files: rows.filter((row) => row.counts.lines.open * 10 <= row.counts.lines.total)
      .length,
    pointsToTrouble: [],
  };
}

function sample(city: boolean) {
  const coverageFiles = measuredFiles(city);
  const partsData = parts.map((name, i) => {
    const rows = files.filter((f) => f.part === name);
    const commit = {
      ...fixture.latest.parts[0].commit,
      productLines: rows.reduce((n, f) => n + f.lines, 0),
      productFiles: rows.length,
      branches: rows.reduce((n, f) => n + f.branches, 0),
      filesOver500Lines: rows.filter((f) => f.lines > 500).length,
      filesOver80Branches: rows.filter((f) => f.branches > 80).length,
      methodsOver15Branches: 151 + i * 43,
      methodsNestedDeeperThan4: 128 - i * 32,
      methodsOver60Lines: 75 + i * 26,
      methodsWithMoreThan7Parameters: 15 + i * 8,
      methods: 14322,
      testFiles: 300,
      testMethods: 875,
      testLines: 185711,
    };
    return {
      name,
      commit,
      base: {
        ...commit,
        productLines: commit.productLines - 3456,
        filesOver80Branches: commit.filesOver80Branches - 3,
        filesOver500Lines: commit.filesOver500Lines + 1,
        methodsOver15Branches: 145 + i * 43,
      },
    };
  });
  const point = fixture.latest.trend[0];
  const trend = [2100000, 2210000, 2289000, 2300000, 2320000, 2500000, 2580000, 2680000].map(
    (lines, i) => ({
      ...point,
      bucketStart: new Date(Date.UTC(2026, 3, 27 + i * 5)).toISOString().slice(0, 10),
      productLines: lines,
      testLines: 400000 + 22000 * i,
      productFiles: 5400 + 100 * i,
      branches: lines * (0.085 + [0, 0.008, 0.002, 0.005, 0.007, 0.008, 0.011, 0.01][i]),
      filesTooComplex: 1200 + [0, 51, 172, 209, 196, 282, 312, 408][i],
      filesTooLong: 1860 + i * 49,
      commit: i === 7 ? fixture.latest.commit : (24578 + i).toString(16).padStart(40, 'a'),
    }),
  );
  const latest = {
    ...fixture.latest,
    parts: partsData,
    trend,
    fileCount: files.length,
    findingCount: 27,
    pointsToTrouble: [
      { metric: 'changes', score: 83 },
      { metric: 'lines', score: 69 },
      { metric: 'branches', score: 64 },
      { metric: 'branches-times-changes', score: 77 },
    ],
  };
  const coverage = {
    ...recorded,
    state: 'complete',
    incompleteSuites: [],
    measurementCommit: latest.commit,
    coverageCommit: latest.commit,
    baseCommit: latest.baseCommit,
    baseLabel: latest.baseLabel,
    summary: summary(coverageFiles),
    parts: parts.map((name) => ({
      name,
      summary: summary(coverageFiles.filter((file) => file.part === name)),
    })),
    files: coverageFiles,
    changedFiles: coverageFiles.filter((file) => file.counts.changedLines?.open),
  };
  const rings = parts.map((part, i) => ({
    part,
    features: features.slice(0, 8 - i),
    linksToCut: [
      { fromFeature: 'Reviews', toFeature: 'Runner', fileCount: 4, featuresFreed: 2 },
      { fromFeature: 'Delivery', toFeature: 'Reviews', fileCount: 2, featuresFreed: 1 },
    ],
  }));
  const dependencies = {
    ...fixture.dependencies,
    rings,
    baseRings: rings.map((r) => ({ ...r, features: r.features.slice(0, 6) })),
  };
  const items = files.slice(0, 27).map((f, i) => ({
    path: f.path,
    part: f.part,
    rule: ['too-complex', 'file-too-long', 'no-direct-test'][i % 3],
    isNew: i < 6,
    isFixed: i > 22,
  }));
  items[26].path = 'src/Retired.cs';
  return { latest, dependencies, items, coverage };
}

async function serveQuality(page: Page, city = false) {
  const { latest, dependencies, items, coverage } = sample(city);
  await page.route(/\/code-quality\//, (route) => {
    const target = new URL(route.request().url());
    const pageSize = Number(target.searchParams.get('pageSize')) || 50;
    const index = Number(target.searchParams.get('page')) || 1;
    const offset = (index - 1) * pageSize;
    const slice = files.slice(offset, offset + pageSize);
    switch (target.pathname.split('/').pop()) {
      case 'coverage':
        return json(route, coverage);
      case 'latest':
        return json(
          route,
          city
            ? {
                ...latest,
                rings: dependencies.rings,
                changedTogetherPairs: [
                  {
                    fileA: files[0].path,
                    fileB: files[3].path,
                    part: files[0].part,
                    coChangeCount: 18,
                  },
                ],
              }
            : latest,
        );
      case 'dependencies':
        return json(route, dependencies);
      case 'findings':
        return json(route, {
          commit: latest.commit,
          items: items.slice(offset, offset + pageSize),
          total: items.length,
          page: index,
          pageSize,
        });
      default: {
        const columns = Object.fromEntries(
          Object.keys(fixture.files)
            .filter((key) => Array.isArray(fixture.files[key as keyof typeof fixture.files]))
            .map((key) => [
              key,
              slice.map((f, j) => {
                const pos = offset + j;
                if (key === 'uses')
                  return [3, 6, 9, 12, 33]
                    .filter((_, k) => pos % (2 + k) < 2)
                    .map((n) => files[(pos + n) % files.length].path);
                if (city && key === 'branches' && pos % 83 === 0) return 216;
                if (city && key === 'usedByCount') return pos % 23;
                if (city && key === 'repairs') return pos % 13 === 0 ? 2 : 0;
                if (key === 'repairs') return pos % 7 === 0 ? 1 : 0;
                if (key === 'usedByCount')
                  return [3, 6, 9, 12, 33].filter(
                    (n, k) => ((pos - n + files.length) % files.length) % (2 + k) < 2,
                  ).length;
                if (key === 'directTestCount') return pos % 4;
                if (key === 'mostBranchesInMethod') return pos % 31;
                if (key === 'deepestNesting') return pos % 7;
                if (key === 'longestMethodLines') return pos % 110;
                return (
                  f[key as keyof typeof f] ??
                  (fixture.files[key as keyof typeof fixture.files] as unknown[])[0]
                );
              }),
            ]),
        );
        return json(route, {
          ...columns,
          commit: latest.commit,
          total: files.length,
          page: index,
          pageSize,
        });
      }
    }
  });
}

function collectErrors(page: Page) {
  const errors: string[] = [];
  page.on('pageerror', (err) => errors.push(err.message));
  page.on('console', (message) => {
    if (message.type() === 'error') errors.push(message.text());
  });
  return errors;
}

test('Recorded coverage and added files', async ({ page }) => {
  const errors = collectErrors(page);
  await serveQuality(page);
  await page.setViewportSize({ width: 1440, height: 950 });
  await page.goto(url + 'code-quality?metric=changedLines');
  const panel = page.getByTestId('project-shell-panel-code-quality');
  const files = panel.getByTestId('metric-file');
  await expect(files).toHaveCount(3);
  await expect(files.first()).toContainText('Handler2.cs');
  await expect(files.first()).toContainText('100 %');
  await expect(files.nth(1)).toContainText('50 %');
  await expect(files.last()).toContainText('0 %');
  const changed = panel.getByRole('row', { name: /Coverage of changed lines/ });
  await expect(changed.getByRole('cell').first()).toHaveText('76.55 %');
  await expect(changed.getByRole('cell').nth(1)).toHaveText('0 %');
  await expect(changed.getByRole('cell').nth(2)).toHaveText('50 %');
  await expect(changed.getByRole('cell').nth(3)).toHaveText('100 %');
  for (const view of ['metrics', 'rules']) {
    if (view === 'rules') {
      await panel.getByRole('tab', { name: 'Rules' }).click();
      const gate = panel
        .getByTestId('quality-gate')
        .filter({ hasText: 'No file without a test is added' });
      await expect(gate).toContainText('0 new');
      await expect(gate).toContainText('Met');
    }
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: 950 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        const focus =
          view === 'metrics'
            ? panel.getByTestId('metric-changedLines')
            : panel.getByRole('heading', { name: 'Quality gates' });
        await focus.evaluate((el) => el.scrollIntoView({ block: 'center' }));
        const rows = view === 'metrics' ? files : panel.getByTestId('quality-gate');
        expect(
          await rows.evaluateAll((els) => els.every((el) => el.scrollWidth <= el.clientWidth + 1)),
        ).toBe(true);
        const folder = path.join(RESULTS_DIR, 'review-' + view);
        fs.mkdirSync(folder, { recursive: true });
        await page.screenshot({ path: path.join(folder, 'after-' + width + '-' + theme + '.png') });
      }
    }
  }
  expect(errors).toEqual([]);
});

async function checkReload(page: Page) {
  const current = page.url();
  await page.reload();
  await expect(page.getByRole('heading', { name: 'Code quality', exact: true })).toBeVisible();
  expect(page.url()).toBe(current);
}

test('Run navigation, old bookmarks and saved report addresses', async ({ page }) => {
  await serveQuality(page);
  await page.setViewportSize({ width: 1440, height: 950 });
  await seed(page);
  await page.goto(url + 'improvements');
  await expect(page.getByTestId('improvements')).toBeVisible();
  await expect(page.getByTestId('studio-view-tab-builds-tests')).toHaveCount(0);
  await page.getByTestId('studio-nav-builds-tests').click();
  await expect(page.getByRole('heading', { name: 'Builds & tests', exact: true })).toBeVisible();
  await page.reload();
  await expect(page.getByTestId('studio-nav-builds-tests')).toHaveAttribute('aria-current', 'page');
  await page.getByTestId('studio-nav-code-quality').click();
  await page.getByRole('combobox', { name: 'Group', exact: true }).selectOption('All');
  await page.getByRole('combobox', { name: 'Topic', exact: true }).selectOption('Change');
  await expect(page.getByText('Files longer than 500 lines', { exact: true })).toHaveCount(0);
  await page.getByTestId('metric-changes').click();
  await expect(page).toHaveURL(/metric=changes/);
  await checkReload(page);
  await expect(page.getByRole('combobox', { name: 'Group', exact: true })).toHaveValue('All');
  await expect(page.getByRole('combobox', { name: 'Topic', exact: true })).toHaveValue('Change');
  await expect(page.getByTestId('metric-changes')).toHaveAttribute('aria-expanded', 'true');
  await expect(page.getByTestId('metric-file').filter({ hasText: 'Handler' })).toHaveCount(6);
  await page.getByRole('tab', { name: 'Dependencies' }).click();
  await page.getByRole('button', { name: 'Interface', exact: true }).click();
  await checkReload(page);
  await expect(page.getByRole('heading', { name: 'Interface', exact: true })).toBeVisible();
  await page.getByRole('tab', { name: 'Rules' }).click();
  const minutes = page.getByRole('spinbutton', { name: /File too complex/ });
  await minutes.fill('75');
  await minutes.blur();
  await page.getByRole('button', { name: 'Fixed 4' }).click();
  await checkReload(page);
  await expect(page.getByText('Removed', { exact: true })).toBeVisible();
  await expect(minutes).toHaveValue('75');
  await page.getByRole('button', { name: 'All 27' }).click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await checkReload(page);
  await expect(page.getByText('Page 2 of 2')).toBeVisible();
  await page.getByRole('tab', { name: 'Trend' }).click();
  await checkReload(page);
  await expect(page.getByRole('heading', { name: 'Lines of product code' })).toBeVisible();
  const earliest = page.getByRole('button', { name: /Lines of product code, 2026-04-27/ });
  await earliest.focus();
  await expect(page.getByTestId('trend-commit').filter({ hasText: 'aaaaaaaaa' })).toHaveCount(6);
  await page.keyboard.press('Tab');
  await expect(page.getByText('2,210,000', { exact: true })).toBeVisible();
  await page.goto(url + 'test-quality');
  await expect(page.getByTestId('last-result')).toBeVisible();
  await page.goto(url + 'test-runs?view=tests');
  await expect(page.getByRole('heading', { name: 'Builds & tests', exact: true })).toBeVisible();
  await expect(page.getByRole('tab', { name: 'Tests', exact: true })).toHaveAttribute(
    'aria-selected',
    'true',
  );
});

for (const width of [1440, 390]) {
  test('Quality report at ' + width, async ({ page }) => {
    const errors = collectErrors(page);
    await serveQuality(page);
    await page.setViewportSize({ width, height: 950 });
    await page.goto(url + 'improvements');
    await expect(page.getByTestId('improvements')).toBeVisible();
    const panel = page.getByTestId('project-shell-panel-code-quality');
    if (width === 1440) {
      const entry = page.getByTestId('studio-nav-code-quality');
      await entry.evaluate((el) =>
        el.addEventListener('click', () => performance.mark('quality-start'), { once: true }),
      );
      await entry.click();
      await expect(panel.getByRole('heading', { name: '46 metrics' })).toBeVisible();
      const elapsed = await page.evaluate(
        () => performance.now() - performance.getEntriesByName('quality-start')[0].startTime,
      );
      fs.writeFileSync(
        path.join(RESULTS_DIR, 'first-content.json'),
        JSON.stringify({
          files: files.length,
          elapsed,
          width,
          source: 'Sidebar click to visible metrics, mocked API',
        }),
      );
      expect(elapsed).toBeLessThan(1000);
    } else {
      await page.goto(url + 'code-quality');
    }
    await expect(page.getByTestId('metric-changes')).toBeVisible();
    for (const view of views) {
      await page.setViewportSize({ width, height: 950 });
      await panel
        .getByRole('tab', { name: view[0].toUpperCase() + view.slice(1), exact: true })
        .click();
      await expect(
        panel.getByRole('heading', {
          name: (
            {
              metrics: '46 metrics',
              dependencies: 'Matrix',
              rules: 'Quality gates',
              trend: 'Lines of product code',
            } as Record<string, string>
          )[view],
          exact: true,
        }),
      ).toBeVisible();
      await expect(panel.getByText('Loading file details…')).toHaveCount(0);
      if (view === 'metrics') {
        await expect(panel.getByText('1,260', { exact: true }).first()).toBeVisible();
        await expect(
          panel
            .getByRole('region', { name: 'Test coverage' })
            .getByText('346,456 open', { exact: true }),
        ).toBeVisible();
      }
      if (view === 'rules') {
        await expect(panel.getByTestId('quality-gate').filter({ hasText: '80 %' })).toContainText(
          '76.55 %',
        );
      }
      if (view === 'dependencies') {
        const cell = panel.getByTestId('dependency-cell').first();
        await cell.focus();
        const description = await cell.getAttribute('aria-label');
        await expect(panel.getByText(description!, { exact: true })).toBeVisible();
        await panel.getByRole('tab', { name: 'Dependencies' }).focus();
      }
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        await page.setViewportSize({ width, height: 950 });
        const height = await panel.evaluate((el) =>
          Math.max(950, el.scrollHeight + el.getBoundingClientRect().top + 42),
        );
        await page.setViewportSize({ width, height: Math.ceil(height) });
        await panel.evaluate((el) => (el.scrollTop = 0));
        await page.screenshot({
          path: path.join(RESULTS_DIR, view, 'after-' + width + '-' + theme + '.png'),
        });
        await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
        const overflow = await panel.evaluate((el) =>
          [document.documentElement, el, ...el.querySelectorAll('section')]
            .filter((n) => n.scrollWidth > n.clientWidth + 1)
            .map((n) => n.tagName),
        );
        expect.soft(overflow).toEqual([]);
        {
          const audit = await new AxeBuilder({ page })
            .include('[data-testid="project-shell-panel-code-quality"]')
            .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
            .analyze();
          const issues = audit.violations.map((v) => [
            v.id,
            v.nodes.slice(0, 2).map((n) => [n.target, n.failureSummary]),
          ]);
          expect.soft(issues).toEqual([]);
        }
      }
    }
    expect(errors).toEqual([]);
  });
}

test('City entry points', async ({ page }) => {
  await serveQuality(page);
  const panel = page.getByTestId('project-shell-panel-code-quality');
  for (const view of ['metrics', 'rules', 'dependencies']) {
    await page.goto(
      url + 'code-quality?view=' + view + (view === 'metrics' ? '&metric=changedLines' : ''),
    );
    const focus =
      view === 'metrics'
        ? panel.getByTestId('metric-file').first()
        : view === 'rules'
          ? panel.locator('tbody tr').last()
          : panel.getByRole('heading', { name: 'Cut these links first' });
    await expect(focus).toBeVisible();
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        await focus.evaluate((el) => el.scrollIntoView({ block: 'center' }));
        const folder = path.join(RESULTS_DIR, 'entry-' + view);
        fs.mkdirSync(folder, { recursive: true });
        await page.screenshot({
          path: path.join(
            folder,
            (process.env.CITY_BEFORE ? 'before-' : 'after-') + width + '-' + theme + '.png',
          ),
        });
      }
    }
    if (view === 'dependencies') {
      await panel.getByRole('button', { name: /in the city/ }).click();
      await expect(page).toHaveURL(/question=ring/);
    } else {
      const file = panel.locator('button.city-link').first();
      await file.click();
      await expect(page).toHaveURL(/file=/);
      await expect(page.locator('app-city-inspector h2')).toBeVisible();
    }
  }
});

async function openCity(page: Page) {
  await serveQuality(page, true);
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(url + 'code-quality');
  await expect(page.getByTestId('metric-changes')).toBeVisible();
  const tab = page.getByRole('tab', { name: 'Code city', exact: true });
  await tab.click();
  const city = page.locator('app-code-city');
  await expect(city.getByRole('radio')).toHaveCount(8);
  return { city, tab, canvas: city.locator('canvas') };
}

test('Code city keyboard, building, draft and pictures', async ({ page }) => {
  test.setTimeout(180000);
  const errors = collectErrors(page);
  const { city, canvas } = await openCity(page);
  const radios = city.getByRole('radio');
  const inspector = city.locator('app-city-inspector');
  await expect(canvas).toBeVisible();
  await expect(inspector.getByRole('button', { name: /Handler/ }).first()).toBeVisible();
  await radios.first().focus();
  for (let i = 0; i < 8; i++) {
    await expect(radios.nth(i)).toBeChecked();
    await expect(inspector.locator('li').first().getByRole('button').first()).toBeVisible();
    if (i === 2) await expect(inspector.locator('li').first()).toContainText('93% covered');
    await page.keyboard.press('ArrowRight');
  }
  await expect(radios.first()).toBeChecked();
  const draft = city.getByRole('button', { name: 'Create card for the first three' });
  await draft.click();
  await expect(page.getByTestId('create-title')).toHaveValue(/risky/);
  await expect(page.getByTestId('create-prompt')).toHaveValue(/Handler.*\.cs[\s\S]*branches/);
  await page.getByTestId('create-dialog-close').click();
  await city.getByRole('button', { name: 'Flat', exact: true }).click();
  await expect(page).toHaveURL(/flat=1/);
  await checkReload(page);
  await expect(canvas).toBeVisible();
  await expect(city.getByText(/Flat\. Ground: lines/)).toBeVisible();
  await page.waitForTimeout(720);
  const box = (await canvas.boundingBox())!;
  // The centre of the plan can fall in a street. Pick a hovered building.
  for (const x of [0.5, 0.55, 0.42, 0.3, 0.72]) {
    await canvas.hover({ position: { x: box.width * x, y: box.height * 0.42 } });

    await page.evaluate(
      () =>
        new Promise<void>((resolve) =>
          requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
        ),
    );
    if (await city.locator('.tip').isVisible()) break;
  }
  await expect(city.locator('.tip')).toBeVisible();
  await page.mouse.down();
  await page.mouse.up();
  await expect(inspector.getByRole('heading').first()).toContainText('Handler');
  await inspector.getByRole('button', { name: /Back to/ }).click();
  await city.getByRole('button', { name: '3D', exact: true }).click();
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      for (const [view, i] of [
        ['risk', 0],
        ['good', 2],
        ['ring', 6],
        ['file', 0],
        ['own', -1],
      ] as const) {
        if (view === 'own') await city.getByRole('button', { name: 'Own view' }).click();
        else await radios.nth(i).evaluate((el: HTMLInputElement) => el.click());
        if (view === 'file') {
          await inspector.locator('button.file').first().click();
          await expect(page).toHaveURL(/file=/);
          await expect(inspector.getByRole('heading').first()).toContainText('Handler');
        }
        if (view === 'good') await expect(draft).toHaveCount(0);
        if (view === 'own') await expect(inspector.locator('li')).toHaveCount(14);
        await city.evaluate((el) => el.scrollIntoView({ block: 'start' }));
        await city.locator('aside').evaluate((el) => (el.scrollTop = 0));
        // Wait for the 620 ms camera flight to finish before capturing the frame.
        await page.waitForTimeout(740);
        const folder = path.join(RESULTS_DIR, 'city-' + view);
        fs.mkdirSync(folder, { recursive: true });
        if (width === 390) {
          const measured = await city.evaluate((el) => {
            const map = el.querySelector<HTMLElement>('.stage')!;
            const height = map.clientHeight;

            return { height, full: el.scrollHeight };
          });
          expect(Math.abs(measured.height - 900 * 0.62)).toBeLessThan(2);
          await inspector.locator('li,dd').last().scrollIntoViewIfNeeded();
          await expect(inspector.locator('li,dd').last()).toBeInViewport();
          // Keep the 900 px phone's stage height when extending the capture to include the inspector.
          await city
            .locator('.stage')
            .evaluate(
              (el: HTMLElement, height) => (el.style.height = height + 'px'),
              measured.height,
            );
          await city.locator('aside').evaluate((el) => (el.scrollTop = 0));
          await page.setViewportSize({ width, height: measured.full + 180 });
          await city.evaluate((el) => el.scrollIntoView({ block: 'start' }));
          const bounds = (await city.boundingBox())!;
          await page.screenshot({
            clip: {
              x: 0,
              y: Math.max(0, Math.floor(bounds.y)),
              width,
              height: Math.ceil(bounds.height),
            },
            path: path.join(folder, 'after-' + width + '-' + theme + '.png'),
          });
          await page.setViewportSize({ width, height: 900 });
          await city
            .locator('.stage')
            .evaluate((el: HTMLElement) => el.style.removeProperty('height'));
        } else
          await page.screenshot({
            path: path.join(folder, 'after-' + width + '-' + theme + '.png'),
          });
        expect.soft(await city.evaluate((el) => el.scrollWidth - el.clientWidth)).toBeLessThan(2);
        if (view === 'risk') {
          const audit = await new AxeBuilder({ page })
            .include('app-code-city')
            .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
            .analyze();
          expect
            .soft(
              audit.violations.map((v) => [v.id, v.nodes.slice(0, 2).map((n) => n.failureSummary)]),
            )
            .toEqual([]);
        }
      }
    }
  }
  expect(errors).toEqual([]);
});

test('Code city file button shows its full path in the Studio tooltip', async ({ page }) => {
  const { city } = await openCity(page);
  const button = city.locator('app-city-inspector button.file').first();
  const tooltip = page.getByRole('tooltip');
  const folder = path.join(RESULTS_DIR, 'city-file-hint');
  fs.mkdirSync(folder, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setSettledTheme(page, theme);
    await button.hover();
    await expect(tooltip).toHaveText(/^\S+\/\S*Handler\S*\.cs$/);
    await page.screenshot({ path: path.join(folder, 'after-1440-' + theme + '.png') });
    await page.mouse.move(0, 0);
    await expect(tooltip).toHaveCount(0);
  }
  await button.focus();
  await expect(tooltip).toHaveCount(1);
  await expect(button).not.toHaveAttribute('title');
});

test('Code city reselects a catalog metric for colour and height', async ({ page }) => {
  await serveQuality(page, true);
  await page.goto(url + 'code-quality?view=metrics&metric=changes');
  await page.getByRole('button', { name: /Show in the city/ }).click();
  const city = page.locator('app-code-city');
  const colour = city.getByRole('combobox', { name: 'Colour' });
  const height = city.getByRole('combobox', { name: 'Height' });
  const label = 'Files changed 10 times or more';
  for (const select of [colour, height]) {
    await select.selectOption({ label: 'Length' });
    await select.selectOption({ label });
  }
  await expect(page).toHaveURL(/colour=changes/);
  await expect(page).toHaveURL(/height=changes/);
  await checkReload(page);
  await expect(colour).toHaveValue('changes');
  await expect(height).toHaveValue('changes');
  await expect(city.getByText(label + ' · low to high')).toBeVisible();
  await expect(city.getByRole('listitem').first()).toContainText(label + ' · 48');
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      await city.locator('aside').evaluate((el) => el.scrollIntoView({ block: 'center' }));
      await page.waitForTimeout(800);
      await page.screenshot({
        path: path.join(RESULTS_DIR, 'city-metric', 'after-' + width + '-' + theme + '.png'),
      });
    }
  }
});

test('Code city keeps the list without WebGL', async ({ page }) => {
  await page.addInitScript(() => {
    const original = HTMLCanvasElement.prototype.getContext;
    Object.defineProperty(HTMLCanvasElement.prototype, 'getContext', {
      value: function (type: string, ...args: unknown[]) {
        return type === 'webgl2' ? null : Reflect.apply(original, this, [type, ...args]);
      },
    });
  });
  const { city } = await openCity(page);
  await expect(city.getByText(/WebGL is unavailable/)).toBeVisible();
  await city.locator('button.file').first().click();
  await checkReload(page);
  await expect(city.getByText('Open branches', { exact: true })).toBeVisible();
  await page.goto(url + 'code-quality?view=metrics&metric=changes');
  await page.getByRole('button', { name: /Show in the city/ }).click();
  await expect(page).toHaveURL(/metric=changes/);
  await expect(city.locator('li')).toHaveCount(14);
});

test('Code city frame rate and renderer lifetime', async ({ page }) => {
  test.setTimeout(150000);
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('Performance.enable');
  const scriptTime = async () => {
    const { metrics } = await cdp.send('Performance.getMetrics');
    return metrics.find((metric) => metric.name === 'ScriptDuration')!.value * 1000;
  };
  await page.addInitScript(() => {
    const gl = WebGL2RenderingContext.prototype;
    const draws = gl.drawElementsInstanced;
    const times: number[] = [];
    const pixel = new Uint8Array(4);
    const probe = { sync: false, samples: [] as number[] };
    const contexts = new Set<WebGL2RenderingContext>();
    Object.assign(window, { cityFrames: times, cityContexts: contexts, probe });
    gl.drawElementsInstanced = function (...args) {
      if (args[4] !== 6300) return draws.apply(this, args);
      const start = performance.now();
      times.push(start);
      contexts.add(this);
      draws.apply(this, args);
      if (probe.sync) {
        this.readPixels(0, 0, 1, 1, this.RGBA, this.UNSIGNED_BYTE, pixel);
        probe.samples.push(performance.now() - start);
      }
    };
  });
  await serveQuality(page, true);
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(url + 'code-quality');
  const metrics = page.getByRole('tab', { name: 'Metrics', exact: true });
  const city = page.getByRole('tab', { name: 'Code city', exact: true });
  await expect(page.getByTestId('metric-changes')).toBeVisible();
  await city.evaluate((el) =>
    el.addEventListener('click', () => performance.mark('start-city'), { once: true }),
  );
  await city.click();
  await page.waitForFunction(
    () => (window as Window & { cityFrames?: number[] }).cityFrames?.length,
  );
  const canvas = page.locator('app-city-stage canvas');
  const frames = () =>
    page.evaluate(() => (window as Window & { cityFrames?: number[] }).cityFrames!.length);
  // Allow the initial camera move to finish, then check that the renderer sleeps.
  await expect(page.locator('app-city-inspector li').first()).toContainText('covered');
  await page.waitForTimeout(1200);
  const idle = await frames();
  await page.waitForTimeout(500);
  const idleFrames = (await frames()) - idle;
  expect(idleFrames).toBe(0);
  const rect = (await canvas.boundingBox())!;
  const x = rect.x + rect.width / 2,
    y = rect.y + rect.height / 2;
  await page.mouse.move(x, y);
  await page.mouse.down();
  const firstDragFrame = await frames();
  const scriptStart = await scriptTime();
  const start = Date.now();
  while (Date.now() - start < 5000)
    await page.mouse.move(
      x + 80 * Math.sin((Date.now() - start) / 420),
      y + 30 * Math.cos((Date.now() - start) / 420),
    );
  const scriptMs = (await scriptTime()) - scriptStart;
  const lastDragFrame = await frames();
  await page.mouse.up();
  const result = await page.evaluate(
    ({ firstDragFrame, lastDragFrame, scriptMs, idleFrames }) => {
      const times = (window as Window & { cityFrames?: number[] }).cityFrames!;
      // Coverage can replace the initial scene and dispose its context before the drag.
      const canvas = document.querySelector<HTMLCanvasElement>('app-city-stage canvas')!;
      const context = canvas.getContext('webgl2')!,
        info = context.getExtension('WEBGL_debug_renderer_info');
      const gpu =
        (info && context.getParameter(info.UNMASKED_RENDERER_WEBGL)) ||
        context.getParameter(context.RENDERER);
      const drag = times.slice(firstDragFrame, lastDragFrame);
      if (drag.length < 2) throw new Error('Too few city frames during the drag');
      const frameMs = (drag.at(-1)! - drag[0]) / (drag.length - 1);
      return {
        gpu,
        width: innerWidth,
        height: innerHeight,
        dpr: devicePixelRatio,
        firstMs: times[0] - performance.getEntriesByName('start-city')[0].startTime,
        fps: 1000 / frameMs,
        frameMs,
        scriptMsPerFrame: scriptMs / drag.length,
        dragFrames: drag.length,
        idleFrames,
      };
    },
    { firstDragFrame, lastDragFrame, scriptMs, idleFrames },
  );
  // A separate drag forces completion with readPixels, keeping the FPS run asynchronous.
  await page.evaluate(() => {
    (window as Window & { probe?: { sync: boolean } }).probe!.sync = true;
  });
  await page.mouse.down();
  await page.mouse.move(x, y, { steps: 25 });
  await page.mouse.up();
  const drawMs = await page.evaluate(() => {
    const probe = (window as Window & { probe?: { sync: boolean; samples: number[] } }).probe!;
    probe.sync = false;
    return probe.samples.reduce((a, b) => a + b, 0) / probe.samples.length;
  });

  for (let i = 0; i < 10; i++) {
    await metrics.click();
    await expect(canvas).toHaveCount(0);
    await expect
      .poll(() =>
        page.evaluate(
          () =>
            [
              ...(window as Window & { cityContexts?: Set<WebGL2RenderingContext> }).cityContexts!,
            ].filter((c) => !c.isContextLost()).length,
        ),
      )
      .toBe(0);
    if (i < 9) {
      await city.click();
      await expect(canvas).toBeVisible();
    }
  }
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  fs.writeFileSync(
    path.join(RESULTS_DIR, 'city-performance.json'),
    JSON.stringify(
      { ...result, drawMsPerFrame: drawMs, files: files.length, cycles: 10, liveContexts: 0 },
      null,
      2,
    ),
  );
  expect(result.gpu).toBeTruthy();
  expect(drawMs).toBeGreaterThan(0);
  expect(result.scriptMsPerFrame).toBeLessThanOrEqual(10);
  expect(result.firstMs).toBeLessThan(2000);
  if (!/swiftshader|llvmpipe|software/i.test(result.gpu)) expect(result.fps).toBeGreaterThan(30);
});

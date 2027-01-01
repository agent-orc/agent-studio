import { expect, test, type Page, type Route } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { mockConnectedHub, stubMockedStudioSession } from '../helpers/mocked-shell';
import { setSettledTheme } from '../helpers/theme';

const PROJECT_NAME = 'Fixture Project';
const RESULTS_DIR = process.env.JOB_RESULTS_DIR
  ?? path.resolve(__dirname, '..', '..', 'playwright-screenshots', 'builds-tests');

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

/** Elements that reach past the right edge of the viewport or scroll sideways themselves. */
async function overflowing(page: Page, content = page.getByTestId('project-shell-panel-builds-tests')): Promise<string[]> {
  return content.evaluate(panel => {
    const width = document.documentElement.clientWidth;
    const found = document.documentElement.scrollWidth > width ? ['document'] : [];
    for (const element of [panel, ...panel.querySelectorAll<HTMLElement>('*')]) {
      const visible = element.getBoundingClientRect().width > 0;
      const scrolls = element.scrollWidth > element.clientWidth + 1 && getComputedStyle(element).display !== 'inline';
      if (element.closest('[aria-hidden=true]') || getComputedStyle(element).visibility === 'hidden') continue;
      if (visible && (element.getBoundingClientRect().right > width + 1 || scrolls && !element.closest('svg, select')))
        found.push(`${element.tagName}.${element.getAttribute('class')}`);
    }
    return found;
  });
}

test.beforeEach(async ({ page }) => {
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  await page.route('**/api/**', route => json(route, []));
  await page.route('**/api/integrations/quality-studio/status**', route => json(route, { connected: false }));
  await stubMockedStudioSession(page, { workspaces: true });
  await page.route(/\/api\/projects\/[^/]+\/milestones(?:\?|$)/, route => json(route, { summary: { unreadCount: 0 }, milestones: [] }));
  await page.route(/\/api\/projects\/[^/]+\/cycle-time/, route => json(route, {}));
  await page.route('**/api/usage/cockpit**', route => json(route, {
    snapshotVersion: 1, workspaceId: 'demo', timeZone: 'UTC', weekStart: 1, generatedAt: '2026-12-29T00:00:00Z',
    calendar: { timeZone: 'UTC', weekStart: 1, dayStartUtc: '', dayEndUtc: '', weekStartUtc: '', weekEndUtc: '' },
    clis: [], cost: null, runs: [], slots: [], sources: {},
  }));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT_NAME, path: '/tmp/fixture-project', rootPath: '/tmp/fixture-project' }]));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
  }));
  await page.route(/\/api\/v1\/studio\/runner\/status(?:\?|$)/, route => json(route, { projects: {} }));
});

const date = (i: number, seconds = 0) => new Date(Date.UTC(2026, 11, 28, 17 - i, 0, seconds)).toISOString();
const failures = [
  { testId: 31, suite: 'Studio.Tests', className: 'Delivery.Gate', name: 'Keeps the previous release', durationMs: 132, message: 'Expected the active release to remain 2.4.1. Received 2.4.2.' },
  { testId: 47, suite: 'frontend', className: 'board.spec.ts', name: 'Restores the selected lane', durationMs: 220, message: 'Expected Ready, received Backlog.' },
];
const checks = Array.from({ length: 60 }, (_, i) => ({
  check: { runId: 'run-' + i, trigger: 'post-merge', commit: (i === 3 ? 0 : i).toString(16).padStart(3, 'a') + '9d4c017d48', finished: i !== 8,
    startedAtUtc: date(i), finishedAtUtc: date(i, i === 8 ? 94 : 420 + (i * 41 % 170)), stages: [] },
  suiteCount: 3, total: i === 8 ? 302 : 14802, redCount: i === 0 ? 2 : i === 6 || i === 21 ? 1 : 0, missingSuites: 0,
}));
const suites = [
  { suite: 'Studio.Tests', total: 11562, passed: 11560, failed: 1, skipped: 1, status: 'reported' },
  { suite: 'frontend', total: 2938, passed: 2937, failed: 1, skipped: 0, status: 'reported' },
  { suite: 'TaskServer.Tests', total: 302, passed: 302, failed: 0, skipped: 0, status: 'reported' },
];
function slice<T>(items: T[]) { return { items, total: items.length, page: 1, pageSize: 200 }; }

async function seed(page: Page, allowed = true, count = 60) {
  const items = failures.map((test, i) => ({ ...test, test: test.className + '.' + test.name, runId: 'run-0', redCount: i ? 3 : 1,
    lastRed: date(0, 420), open: true, card: i ? 'FIX-72' : '', takenBy: i ? 'Ella' : '', cause: i ? 'The browser restores the filter after the first render.' : '',
    judgment: i ? 'Flaky' : 'Not decided', recent: Array.from({ length: 16 }, (_, j) => j === 15 || (i && j === 9) ? 'failed' : j === 7 ? 'no observation' : 'passed'),
    mutedUntil: '',
  }));
  await page.route(/\/api\/projects\/[^/]+\/test-runs\/.*/, route => {
    const url = new URL(route.request().url());
    const key = url.pathname.split('/test-runs/')[1];
    if (key === 'checks') return json(route, slice(checks.slice(0, count)));
    if (key === 'findings') return json(route, { items, suites: suites.map(s => s.suite), canWrite: allowed, canMute: allowed });
    if (key.startsWith('findings/')) {
      const row = items.find(item => String(item.testId) === key.split('/')[1])!;
      const body = route.request().postDataJSON();
      if (body.action === 'take') row.takenBy = 'Alex';
      if (body.action === 'cause') row.cause = body.cause;
      if (body.action === 'card') row.card = 'FIX-82';
      return json(route, row);
    }
    if (key.endsWith('/cards')) return json(route, [{key:'FIX-81',title:'Keep release data on rollback'}]);
    if (key.startsWith('checks/')) {
      const summary = checks.find(row => row.check.runId === key.split('/')[1])!;
      const stages = [{name:'Build',durationMs:43000},{name:'Studio.Tests',durationMs:210000},
        {name:'frontend',durationMs:146000},{name:'TaskServer.Tests',durationMs:21000}];
      return json(route, { check:{...summary.check, stages}, suites:slice(suites), redTests:slice(failures.slice(0,summary.redCount)),
        stageCount: stages.length, stagePage: 1 });
    }
    if (key.endsWith('/history')) return json(route, slice(checks.slice(0,10).map(row => ({
      runId:row.check.runId,finishedAtUtc:row.check.finishedAtUtc,durationMs:120,outcome:row.redCount ? 'failed' : 'passed',
      message:row.redCount ? failures[0].message : null,
    }))));
    const stats = [...failures, ...['Honours the retry limit', 'Keeps the evidence link', 'Restores a saved route', 'Uses the active project'].map(
      (name,i) => ({ name, testId: i + 80, suite: i % 2 ? 'TaskServer.Tests' : 'Studio.Tests', className: i % 2 ? 'Cards.History' : 'Delivery.Gate' }))]
      .map((test,i) => ({ ...test, totalMs: (6-i)*3015, typicalMs: (6-i)*55, redCount: items[i]?.redCount ?? 0 }))
      .filter(test => (!url.searchParams.get('suite') || test.suite === url.searchParams.get('suite'))
        && test.name.toLowerCase().includes(url.searchParams.get('search')?.toLowerCase() || ''));
    if (url.searchParams.get('sort') === 'red') stats.sort((a, b) => b.redCount - a.redCount);
    return json(route, slice(stats));
  });
  await page.route('**/test-quarantines/start', route => {
    const request = route.request().postDataJSON();
    if (request.kind !== 'report-only' || request.card !== 'FIX-82' || request.test !== items[0].test)
      return route.fulfill({ status: 400 });
    items[0].mutedUntil = '2027-01-04T17:07:00Z';
    return json(route, { expiresAtUtc: items[0].mutedUntil });
  });
}

for (const width of [1280, 390]) {
  test('Full checks at ' + width, async ({page}) => {
    await page.setViewportSize({width,height:950});
    const errors: string[] = [];
    page.on('pageerror', err => errors.push(err.message));
    page.on('console', message => {
      if (message.type() === 'error') errors.push(message.text());
    });
    await seed(page);
    await page.goto('/#/projects/PROJ-001/' + (width > 390 ? 'quality-studio' : 'test-quality'));
    const rail = page.getByTestId('project-shell-rail-builds-tests');
    if (width > 390) {
      await expect(rail).toBeVisible();
      await rail.scrollIntoViewIfNeeded();
      await rail.evaluate(node => node.addEventListener('click', () => performance.mark('check-open'), { once:true }));
      await rail.click();
    }
    const result = page.getByTestId('last-result');
    await expect(result).toContainText('14,802');
    if (width > 390) {
      const ms = await page.evaluate(() => performance.now() - performance.getEntriesByName('check-open')[0].startTime);
      fs.writeFileSync(path.join(RESULTS_DIR,'first-content.json'), JSON.stringify({checks:60,width,ms,source:'Rail click to visible result, mocked HTTP'},null,2));
      expect(ms).toBeLessThan(1000);
    }
    const panel = page.getByTestId('project-shell-panel-builds-tests');
    await expect(panel.getByRole('button', { name: /interrupted/i })).toHaveCount(1);
    await expect(panel.getByRole('button', { name: /full check passed/i })).toHaveCount(56);
    const capture = async (view: string) => {
      await panel.evaluate(element => element.scrollTop = 0);
      for (const theme of ['light','dark'] as const) {
        await setSettledTheme(page, theme);
        await page.screenshot({path:path.join(RESULTS_DIR,view,'after-'+width+'-'+theme+'.png')});
        const full = await panel.evaluate(element => element.scrollHeight - element.clientHeight);
        if (full > 1) {
          await page.setViewportSize({ width, height: 950 + full });
          await page.screenshot({path:path.join(RESULTS_DIR,view,'full-'+width+'-'+theme+'.png')});
          await page.setViewportSize({width,height:950});
        }
      }
      const overflow = await overflowing(page);
      expect(overflow, view + ' fits its panel').toEqual([]);
    };
    await expect(panel.getByText('TaskServer.Tests').first()).toBeVisible();
    await expect(panel.getByText('FIX-72')).toBeVisible();
    const suiteHeaders = panel.getByRole('table', { name: 'Test suites' }).getByRole('columnheader');
    const checkSuiteLayout = async () => {
      if (width === 1280) {
        await expect(suiteHeaders).toHaveText(['Suite', 'Tests', 'Red', 'Duration']);
      } else {
        await expect(suiteHeaders).toHaveCount(0);
      }
    };
    await checkSuiteLayout();
    const bar = panel.getByRole('button', { name: /interrupted/i });
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await bar.hover();
    await expect(page.getByRole('tooltip')).toContainText(/interrupted/i);
    await expect(page.getByRole('tooltip')).toHaveCSS('animation-duration', '0s');
    await capture('overview');
    await bar.press('Escape');
    await expect(page.getByRole('tooltip')).toHaveCount(0);
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    await panel.getByRole('button',{name:'Open the check'}).click();
    await expect(panel.getByText('FIX-81')).toBeVisible();
    await expect(page).toHaveURL(/run=run-0/);
    await expect(panel.getByText(failures[0].message)).toBeVisible();
    await checkSuiteLayout();
    for (const failure of failures) {
      const metadata = panel.getByText(failure.suite + ' · ' + failure.durationMs + ' ms', { exact: true });
      await expect(metadata).toBeVisible();
    }
    await capture('check');
    await panel.getByRole('tab',{name:'Tests',exact:true}).click();
    await expect(panel.getByText('Honours the retry limit')).toBeVisible();
    await capture('tests');
    await panel.getByLabel('Sort by').selectOption('red');
    await expect(panel.getByLabel('Sort by')).toHaveValue('red');
    await expect(panel.getByRole('table', { name: 'Tests' }).locator('tbody tr').first())
      .toContainText(failures[1].name);
    await panel.getByRole('combobox', {name:'Suite', exact:true}).selectOption('frontend');
    await expect(panel.getByText('Honours the retry limit')).toHaveCount(0);
    await panel.getByRole('combobox', {name:'Suite', exact:true}).selectOption('');
    await expect(panel.getByText('Honours the retry limit')).toBeVisible();
    await panel.getByRole('searchbox').fill('Honours');
    await expect(panel.getByText('Restores the selected lane')).toHaveCount(0);
    await panel.getByText('Honours the retry limit').click();
    await expect(page).toHaveURL(/test=80/);
    await expect(panel.getByRole('table',{name:'Test history'})).toBeVisible();
    await page.reload();
    await expect(panel.getByRole('table',{name:'Test history'})).toBeVisible();
    await panel.getByRole('button',{name:'Back to list'}).click();
    await expect(panel.getByRole('searchbox')).toBeVisible();
    await expect(page).not.toHaveURL(/test=80/);
    await panel.getByRole('tab',{name:'Red and flaky'}).click();
    await expect(page.getByRole('alertdialog')).toHaveCount(0);
    await expect(page).toHaveURL(/view=red/);
    await expect(page).not.toHaveURL(/test=80/);
    await expect(panel.getByText('Flaky', {exact:true})).toBeVisible();
    const history = panel.getByRole('img', { name: /^Recent checks, oldest first:/ }).first();
    await history.getByText('×', { exact: true }).hover();
    await expect(page.getByRole('tooltip')).toHaveText('failed');
    await capture('red');
    await panel.getByRole('button',{name:'Record the cause'}).first().click();
    await panel.getByRole('textbox').fill('The migration did not run.');
    await panel.getByRole('button',{name:'Take it'}).click();
    await expect(panel).toContainText('Alex');
    await expect(panel.getByRole('textbox')).toHaveValue('The migration did not run.');
    let finishSave!: () => void;
    const pending = new Promise<void>(resolve => finishSave = resolve);
    await page.route('**/test-runs/findings/31', async route => {
      await pending;
      await route.fallback();
    }, { times: 1 });
    await panel.getByRole('button',{name:'Save cause'}).click();
    try {
      await expect(panel.getByRole('textbox')).toHaveJSProperty('readOnly', true);
      await expect(panel.getByRole('button', { name: 'Save cause' })).toHaveAttribute('aria-busy', 'true');
      await capture('saving');
    } finally {
      finishSave();
    }
    await expect(panel).toContainText('The migration did not run.');
    await panel.getByRole('button',{name:'Create card'}).click();
    const newCard = panel.getByRole('link', { name: 'FIX-82', exact: true });
    await newCard.focus();
    await expect(newCard).toHaveAccessibleDescription('FIX-82');
    await capture('card');
    await newCard.press('Escape');
    await expect(page.getByRole('tooltip')).toHaveCount(0);
    await expect(newCard).toBeFocused();
    await panel.getByRole('button',{name:'Mute for a week'}).first().click();
    await expect(panel).toContainText('Muted until');
    await capture('muted');
    await page.reload();
    await expect(panel.getByText('FIX-82')).toBeVisible();
    await expect(panel).toContainText('4 Jan 2027');
    await panel.getByRole('tab',{name:'Overview'}).click();
    await expect(panel.getByText('Alex')).toBeVisible();
    await expect(panel).toContainText('The migration did not run.');
    expect(errors).toEqual([]);
  });
}

test('a reader sees red facts without write actions', async ({page}) => {
  await seed(page, false);
  await page.goto('/#/projects/PROJ-001/test-runs?view=red');
  await expect(page.getByText('Flaky',{exact:true})).toBeVisible();
  for (const name of ['Take it','Record the cause','Create card','Mute for a week'])
    await expect(page.getByRole('button',{name})).toHaveCount(0);
});

test('the first full check explains the empty page', async ({page}) => {
  await seed(page, false, 0);
  await page.goto('/#/projects/PROJ-001/builds-tests');
  await expect(page.getByText('The first full check fills this page.')).toBeVisible();
});
for (const width of [1440, 390]) {
  test('Impacted tests at ' + width, async ({ page }) => {
    await page.setViewportSize({ width, height: width === 390 ? 2250 : 1550 });
    await seed(page);
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => {
      if (message.type() === 'error') errors.push(message.text());
    });
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await mockConnectedHub(page);
    await page.route('**/healthz', route => route.fulfill({ status: 200, body: 'Healthy' }));
    const cards = ['Keep release data on rollback', 'Reject expired releases', 'Restore a saved release', 'Update release notes']
      .map((title, index) => ({ cardKey: 'FIX-' + (81 + index), title, reviewedAt: date(index) }));
    await page.route(/\/impacted-tests\/cards(\?|$)/, route => json(route, { cards }));
    await page.route(/\/impacted-tests\/cards\/FIX-/, route => {
      const index = Number(route.request().url().split('FIX-')[1]) - 81;
      const legacy = index === 2;
      const files = ['ReleaseTests', 'RollbackTests', 'HistoryTests'].map((name, order) => ({
        path: 'Studio.Tests/' + name + '.cs', project: legacy ? '' : 'Studio.Tests',
        order: legacy ? 0 : order, partOfChange: !legacy && order === 0,
        changedSource: legacy ? null : order === 0, selected: order !== 2,
        estimatedSeconds: [2, 119.4, 720][order], cases: legacy ? 0 : 5,
        matchedTypes: legacy || !order ? [] : [{ type: 'Release', testFileCount: 2 }],
        classes: legacy ? [] : [name],
      }));
      const limits = [2, 5, 10, 20].map(limitMinutes => {
        const filesRun = limitMinutes === 20 ? 3 : 2;
        return { limitMinutes, isReviewLimit: limitMinutes === 10, filesRun, filesMatched: 3,
          filesWaiting: 3 - filesRun, runSeconds: filesRun === 3 ? 841.4 : 121.4, totalSeconds: 841.4,
          earlierRedCaught: filesRun - 1, selectedPaths: files.slice(0, filesRun).map(file => file.path) };
      });
      if (index === 3) return json(route, { ...cards[index], mode: 'noMatch', audit: null, limits: [], redTests: [] });
      return json(route, { ...cards[index], mode: legacy ? 'legacy' : 'structured',
        audit: { files, totalMatchedFiles: 3, totalSeconds: 841.4, timeLimitMinutes: 10 },
        limits: legacy ? limits.filter(limit => limit.isReviewLimit) : limits, earlierRedMatched: 2, redTests: index === 1 ? [{
          incidentId: 'incident-history', testName: 'HistoryTests.RejectsExpiredRelease', matchedFilePath: files[2].path, matchedFileOrder: 2,
          matchedFileEstimatedSeconds: 720, limits: limits.map(limit => ({ limitMinutes: limit.limitMinutes, found: limit.filesRun === 3 })),
        }] : [] });
    });
    await page.goto('/#/projects/PROJ-001/test-quality');
    await page.getByRole('tab', { name: 'Impacted tests' }).click();
    const tab = page.getByTestId('project-shell-panel-builds-tests').getByRole('tabpanel');
    for (const [index, view] of ['matching', 'fault', 'legacy', 'empty'].entries()) {
      if (view !== 'matching') await page.getByTestId('impacted-tests-change').click();
      await page.getByTestId('impacted-tests-search').fill(cards[index].cardKey);
      const option = page.getByTestId('impacted-tests-option-' + cards[index].cardKey);
      if (view === 'matching') {
        await expect(option).toBeVisible();
        const search = page.getByTestId('impacted-tests-search');
        await search.press('ArrowDown');
        await expect(option).toBeFocused();
        await option.press('Escape');
        await expect(search).toBeFocused();
        await expect(option).toBeHidden();
        await search.press('ArrowDown');
        await expect(option).toBeVisible();
        await search.press('Tab');
        await expect(option).toBeFocused();
        await option.press('Enter');
      } else {
        await option.click();
      }
      await expect(page.getByTestId('impacted-tests-picked')).toContainText(cards[index].title);
      await expect(page).toHaveURL(new RegExp('card=' + cards[index].cardKey));
      if (view === 'legacy') {
        await expect(page.getByTestId('impacted-tests-legacy-note')).toContainText('Studio did not store');
        await expect(page.getByTestId('impacted-tests-slider')).toHaveCount(0);
      }
      if (view === 'empty') await expect(page.getByText('No matching test files recorded')).toBeVisible();
      if (view === 'matching') {
        await expect(page.getByTestId('impacted-tests-tiles')).toContainText('1 of 2');
        await expect(page.getByText('Tests that later turned red on this change')).toHaveCount(0);
      }
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        // The shared tab rail scrolls by design. Check this tab's content and the viewport.
        expect(await overflowing(page, tab), view + ' fits its panel in ' + theme).toEqual([]);
        await page.screenshot({ path: path.join(RESULTS_DIR, view, `after-${width}-${theme}.png`) });
      }
      if (view === 'fault') {
        await expect(page.getByText('The review misses the fault')).toBeVisible();
        await expect(page.getByText('Was red')).toBeVisible();
        await page.getByTestId('impacted-tests-slider').press('End');
        await expect(page.getByText('The review finds the fault')).toBeVisible();
        await expect(page.getByTestId('impacted-tests-tiles')).toContainText('3 of 3');
        for (const theme of ['light', 'dark'] as const) {
          await setSettledTheme(page, theme);
          expect(await overflowing(page, tab), 'the fault result fits its panel in ' + theme).toEqual([]);
          await page.screenshot({ path: path.join(RESULTS_DIR, view, `found-${width}-${theme}.png`) });
        }
      }
    }
    expect(errors).toEqual([]);
  });
}

import { seedBuilds as seed, failures } from '../helpers/builds-tests-fixture';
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
async function overflowing(page: Page): Promise<string[]> {
  return page.getByTestId('project-shell-panel-builds-tests').evaluate(panel => {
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
  await mockConnectedHub(page);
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
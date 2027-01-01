import { expect, test, type Page, type Route } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { improvementCardsFixture, lossListFixture, missedFaultsFixture } from '../../src/app/features/improvements/components/improvements-page/improvements-fixtures';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';

/** Insights view "Improvements" (AGT-5423), fully mocked: desktop and phone in both themes. */
const PROJECT_NAME = 'Fixture Project';
const RESULTS_DIR = process.env.JOB_RESULTS_DIR
  ?? path.resolve(__dirname, '..', '..', 'playwright-screenshots', 'project-improvements');

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

/** Elements that reach past the right edge of the viewport or scroll sideways themselves. */
async function overflowing(page: Page): Promise<string[]> {
  return page.getByTestId('project-shell-panel-improvements').evaluate(panel => {
    const width = document.documentElement.clientWidth;
    const found = document.documentElement.scrollWidth > width ? ['document'] : [];
    for (const element of [panel, ...panel.querySelectorAll<HTMLElement>('*')]) {
      const visible = element.getBoundingClientRect().width > 0;
      const scrolls = element.scrollWidth > element.clientWidth + 1 && getComputedStyle(element).display !== 'inline';
      if (visible && (element.getBoundingClientRect().right > width + 1 || scrolls && !element.closest('svg, select')))
        found.push(`${element.tagName}.${element.getAttribute('class')}`);
    }
    return found;
  });
}

test.beforeEach(async ({ page }) => {
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page, { workspaces: true });
  await page.route(/\/api\/projects\/[^/]+\/milestones(?:\?|$)/, route => json(route, { summary: { unreadCount: 0 }, milestones: [] }));
  await page.route(/\/api\/projects\/[^/]+\/cycle-time/, route => route.fulfill({ status: 503, contentType: 'application/json', body: '{}' }));
  await page.route('**/api/usage/cockpit**', route => route.fulfill({ status: 503, contentType: 'application/json', body: '{}' }));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT_NAME, path: '/tmp/fixture-project', rootPath: '/tmp/fixture-project' }]));
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
  }));
  await page.route(/\/api\/v1\/studio\/runner\/status(?:\?|$)/, route => json(route, { projects: {} }));
  await page.route(/\/api\/projects\/[^/]+\/improvements\/losses$/, route => json(route, lossListFixture()));
  await page.route(/\/api\/projects\/[^/]+\/improvements\/missed-faults$/, route => json(route, missedFaultsFixture()));
  await page.route(/\/api\/projects\/[^/]+\/improvements$/, route => json(route, improvementCardsFixture()));
});

for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
  test(`Improvements fits ${viewport.width} x ${viewport.height} in both themes`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport);
    const problems: string[] = [];
    const reads: string[] = [];
    page.on('pageerror', error => problems.push(error.message));
    page.on('request', request => { if (request.url().includes('/improvements')) reads.push(new URL(request.url()).pathname); });

    await page.goto('/#/projects/PROJ-001/improvements');
    const view = page.getByTestId('improvements');
    await expect(view.getByRole('heading', { name: 'Improvements', exact: true })).toBeVisible();
    await expect(page.getByTestId('improvements-meta')).toHaveText('Seven days up to 27 Dec. 154 finished cards.');
    await expect(view.locator('[data-loss]')).toHaveCount(8);
    const lane = view.locator('[data-loss="wait.integration-lane"]');
    await lane.getByRole('button').click();
    await expect(lane.getByRole('link', { name: 'AGT-5410' })).toHaveAttribute('href', '#/tasks/AGT-5410');

    const missed = view.locator('[data-reason="not-selected-rule-test"]');
    await missed.getByRole('button').click();
    await expect(missed.getByRole('link', { name: 'AGT-5402' })).toHaveAttribute('href', '#/tasks/AGT-5402');
    await expect(missed.getByRole('link', { name: 'Open the run' }).first()).toHaveAttribute('href', /view=operations&run=pm-window-20261224-1$/);

    const links = await Promise.all((await missed.locator('.fault').first().getByRole('link').all()).map(link => link.boundingBox()));
    expect(new Set(links.map(box => Math.round(box!.y + box!.height / 2))).size).toBe(1);

    const takenBack = view.locator('[data-card="AGT-5298"] [data-step]');
    await expect(takenBack).toHaveCount(6);
    await expect(takenBack.last()).toContainText('Taken back');
    await expect(view.locator('[data-card="AGT-5440"] [data-step="cause"]')).toContainText('Not recorded');

    if (viewport.width < 700) {
      for (const target of await view.locator('button, a, select').all()) {
        const box = (await target.boundingBox())!;
        expect(box.height, await target.innerText()).toBeGreaterThanOrEqual(44);
        expect(box.width, await target.innerText()).toBeGreaterThanOrEqual(44);
      }
    } else {
      await expect(page.getByTestId('studio-view-tab-improvements')).toHaveAttribute('aria-selected', 'true');
    }

    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
      expect(await overflowing(page)).toEqual([]);
      const name = `improvements--${viewport.width}x${viewport.height}--${theme}--mocked`;
      const file = path.join(RESULTS_DIR, `${name}.png`);
      await page.screenshot({ path: file, animations: 'disabled' });
      await testInfo.attach(name, { path: file, contentType: 'image/png' });
      await page.getByTestId('improvements-missed').evaluate(section => section.scrollIntoView({ block: 'end' }));
      await page.screenshot({ path: file.replace('--mocked', '--missed-faults--mocked'), animations: 'disabled' });
      await view.evaluate(element => element.scrollIntoView({ block: 'start' }));
      await page.getByTestId('improvements-closed').evaluate(section => section.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: file.replace('--mocked', '--cards--mocked'), animations: 'disabled' });
      await view.evaluate(element => element.scrollIntoView({ block: 'start' }));
    }
    expect(reads).toHaveLength(3);
    expect(problems).toEqual([]);
  });
}

test('the sidebar item Insights still opens Cycle time and Improvements is the first tab', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/projects/PROJ-001/improvements');
  await expect(page.getByTestId('improvements')).toBeVisible();
  await page.getByTestId('studio-nav-insights').click();
  await expect(page).toHaveURL(/\/cycle-time/);
  await page.getByTestId('studio-view-tab-improvements').click();
  await expect(page).toHaveURL(/\/improvements/);
});

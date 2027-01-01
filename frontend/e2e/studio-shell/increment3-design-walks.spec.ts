import { expect, test, type Page } from '@playwright/test';
import { mkdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';
import { FIXTURE_PROJECT } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import {
  FIXTURE_PREVIOUS_WALK, FIXTURE_WALK, fixtureDesignWalkList,
} from '../../src/app/features/progress-story/testing/design-walk-fixtures';

/**
 * AGT-5057: one entry per weekly Design walk in Progress & Story on the
 * isolated demo stack (`npm run e2e` selects the demo profile for
 * studio-shell/increment3-*).
 *
 * The routed tests answer the design walk API from fixtures shaped like the
 * backend list, with the pinned Design walk reference images as captures, so
 * every count is known. One test reads the real design walk API of the demo
 * backend. The entry is captured in both themes at 1440 and 390 px.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5057'), 'design-walks');
const REFERENCE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'reference');
const WALKS_PATH = `/api/projects/${encodeURIComponent(FIXTURE_PROJECT)}/design-walks`;
const PROJECT_SLUG = 'demo-app';
const WIDTHS = [1440, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(240_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
});

/** Answer the design walk API of the demo project from fixtures and serve the captures from the pinned references. */
async function routeWalks(page: Page): Promise<string[]> {
  const requests: string[] = [];
  await page.route('**/fixture-walks/**/*.png', route => route.fulfill({
    contentType: 'image/png',
    body: readFileSync(resolve(REFERENCE, new URL(route.request().url()).pathname.split('/').pop()!)),
  }));
  await page.route(url => url.pathname === WALKS_PATH, route => {
    requests.push(`${route.request().method()} ${new URL(route.request().url()).pathname}`);
    return route.fulfill({ json: fixtureDesignWalkList(FIXTURE_PROJECT) });
  });
  return requests;
}

async function openProgress(page: Page): Promise<void> {
  await page.goto(`/#/progress/${PROJECT_SLUG}`);
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('progress-story')).toHaveAttribute('data-project', FIXTURE_PROJECT, { timeout: 30_000 });
}

const walk = (page: Page, id: string) => page.locator(`[data-testid="design-walk"][data-walk="${id}"]`);

test('Progress & Story shows a design walk entry with its week, findings, before and after captures and card states', async ({ page }) => {
  const requests = await routeWalks(page);
  await openProgress(page);
  const walks = page.getByTestId('design-walk');
  await expect(walks).toHaveCount(2);
  expect(await walks.evaluateAll(nodes => nodes.map(node => node.getAttribute('data-walk')))).toEqual([FIXTURE_WALK, FIXTURE_PREVIOUS_WALK]);
  expect(requests).toContain(`GET ${WALKS_PATH}`);

  const entry = walk(page, FIXTURE_WALK);
  await entry.scrollIntoViewIfNeeded();
  await expect(entry.getByTestId('design-walk-week')).toHaveText('2026-W50');
  await expect(entry.getByTestId('design-walk-title')).toHaveText('Design walk · Week 50 · 11 Dec 2026');
  await expect(entry.getByTestId('design-walk-state')).toContainText('3 findings');
  await expect(entry.getByTestId('design-walk-kind')).toContainText('Soft rules');
  await expect(entry.getByTestId('design-walk-kind')).toContainText('3');
  await expect(entry.getByTestId('design-walk-rule-count')).toHaveText(['2', '1', '0']);
  await expect(entry.getByTestId('design-walk-rule-change')).toHaveText(['+1', '±0', '−2']);

  const findings = entry.getByTestId('design-walk-finding');
  await expect(findings).toHaveCount(3);
  const first = findings.first();
  await expect(first.getByTestId('design-walk-region')).toContainText('empty right third');
  const before = first.getByTestId('design-walk-before').locator('img');
  const after = first.getByTestId('design-walk-after').locator('img');
  await expect(before).toHaveAttribute('src', `/fixture-walks/${FIXTURE_PREVIOUS_WALK}/overview-light.png`);
  await expect(after).toHaveAttribute('src', `/fixture-walks/${FIXTURE_WALK}/overview-light.png`);
  await before.scrollIntoViewIfNeeded();
  await expect.poll(() => before.evaluate(image => (image as HTMLImageElement).naturalWidth)).toBe(1440);
  await expect(findings.nth(2).getByTestId('design-walk-before')).toContainText('No capture from an earlier walk');

  const cards = entry.getByTestId('design-walk-card');
  await expect(cards).toHaveCount(2);
  await expect(cards.first().getByTestId('design-walk-card-key')).toHaveAttribute('href', '#/tasks/DEMO-118');
  await expect(cards.first().getByTestId('design-walk-card-state')).toContainText('Card open');
  await expect(cards.first().getByTestId('design-walk-card-lane')).toHaveText('In Progress');
  await expect(cards.nth(1).getByTestId('design-walk-card-state')).toContainText('Waits for the team lead');
  await expect(walk(page, FIXTURE_PREVIOUS_WALK).getByTestId('design-walk-card-state')).toContainText('Card done');
});

test('the real design walk API of the demo backend answers the Progress view', async ({ page, request }) => {
  const response = await request.get(WALKS_PATH);
  expect(response.status(), await response.text()).toBe(200);
  const body = await response.json() as { project: string; walks: unknown[] };
  expect(body.project).toBe(FIXTURE_PROJECT);
  expect(Array.isArray(body.walks)).toBe(true);
  expect((await request.get('/api/projects/no-such-project/design-walks')).status()).toBe(404);

  await openProgress(page);
  const section = page.getByTestId('design-walks');
  await expect(section).toBeVisible();
  await expect(section.getByTestId('design-walk')).toHaveCount(body.walks.length);
  if (!body.walks.length) await expect(section.getByTestId('design-walks-empty')).toBeVisible();
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the design walk entry in ${theme} at ${width} px`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      await routeWalks(page);
      await openProgress(page);
      await setTheme(page, theme);
      const entry = walk(page, FIXTURE_WALK);
      await expect(entry).toBeVisible();
      await page.getByTestId('design-walks').scrollIntoViewIfNeeded();
      for (const image of await entry.locator('img').all()) {
        await image.scrollIntoViewIfNeeded();
        await expect.poll(() => image.evaluate(node => (node as HTMLImageElement).complete && (node as HTMLImageElement).naturalWidth > 0)).toBe(true);
      }
      await page.evaluate(() => document.fonts.ready);
      // No horizontal overflow at either width.
      expect(await entry.evaluate(node => node.scrollWidth <= node.clientWidth + 1)).toBe(true);
      await page.getByTestId('design-walks').scrollIntoViewIfNeeded();
      await page.waitForTimeout(300);
      await page.screenshot({ path: resolve(RESULTS, `design-walk-viewport-${theme}-${width}.png`) });
      // The shell scrolls inside its main column, so a tall viewport shows the whole entry.
      await page.setViewportSize({ width, height: width === 390 ? 4200 : 2600 });
      await entry.scrollIntoViewIfNeeded();
      await page.waitForTimeout(300);
      await entry.screenshot({ path: resolve(RESULTS, `design-walk-entry-${theme}-${width}.png`) });
    });
  }
}

import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { dismissDevErrorDialog, setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5403: a page that is still loading, or whose read failed, never states a
 * zero or an empty list. The demo workspace answers for real; the spec only
 * delays, fails or holds those answers on their way to the browser.
 */
const PAGES = [
  { name: 'overview', hash: '#/overview', ready: 'work-overview', figure: 'work-tile-escalated-value', lane: 'escalated' },
  { name: 'development', hash: '#/development', ready: 'run-development', figure: 'run-kpi-ready-value', lane: 'ready' },
  { name: 'delivery', hash: '#/delivery', ready: 'run-delivery', figure: 'run-kpi-deploys-value', lane: null },
  { name: 'operations', hash: '#/operations', ready: 'run-operations', figure: 'run-tile-escalations-value', lane: null },
  { name: 'decisions', hash: '#/decisions', ready: 'decisions-area', figure: 'decisions-lane-sum', lane: null },
  { name: 'goals', hash: '#/workspace/team/goals', ready: 'workspace-goals', figure: 'workspace-goals-meta', lane: null },
  { name: 'team', hash: '#/workspace/team?tab=people', ready: 'team-page', figure: null, lane: null },
  { name: 'team-manage', hash: '#/workspace/team?tab=manage', ready: 'team-page', figure: 'team-pool', lane: null },
] as const;

const capture = process.env.FIRST_LOAD_CAPTURE;

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.beforeEach(() => {
  test.skip(process.env.PW_PREBUILT !== '1' || process.env.PW_E2E_PROFILE !== 'demo',
    'Requires the isolated demo workspace seeded by npm run e2e.');
});

/** The session answers decide whether the shell shows at all, so failures and holds leave them alone. */
function isSession(route: Route): boolean {
  return /\/auth\/status$/.test(new URL(route.request().url()).pathname);
}

const DELAY_MS = 3_000;
/** Navigation, view bar, header counters, page and status bar: every place that states a figure. */
const PLACES = ['studio-viewbar', 'studio-titlebar-defaults', 'studio-main', 'studio-attention-trigger', 'studio-project-picker', 'studio-statusbar'];
const EMPTY_SENTENCE = /\b(nothing|none|no [a-z-]+)\b[^.]*/i;

/** Visible texts of the shell that state a zero or say that there is nothing. */
async function claims(page: Page): Promise<string[]> {
  const texts = await page.evaluate(places => {
    const roots = [...document.querySelectorAll('nav[aria-label="Studio areas"]'),
      ...places.flatMap(id => [...document.querySelectorAll(`[data-testid="${id}"]`)])];
    return roots.flatMap(root => {
      const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      const found: string[] = [];
      while (walker.nextNode()) {
        const parent = walker.currentNode.parentElement!;
        const text = walker.currentNode.textContent!.replace(/\s+/g, ' ').trim();
        if (text && parent.checkVisibility({ visibilityProperty: true })) found.push(text);
      }
      return found;
    });
  }, PLACES);
  return texts.filter(text => /(?<![\d.,:])0(?![\d.,:])/.test(text) || EMPTY_SENTENCE.test(text));
}

/**
 * Left and top edge of each navigation and header text that has no digit, by its text. The project picker is
 * measured from its own edge: the workspace picker, a control and not a counter, appears before it with the registry.
 */
async function textEdges(page: Page): Promise<Record<string, string>> {
  return page.evaluate(() => {
    const edges: Record<string, string> = {};
    for (const root of document.querySelectorAll(
      'nav[aria-label="Studio areas"], [data-testid="studio-viewbar"], [data-testid="studio-attention-trigger"], [data-testid="studio-project-picker"]')) {
      const origin = root.matches('[data-testid="studio-project-picker"]') ? root.getBoundingClientRect().left : 0;
      const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      while (walker.nextNode()) {
        const text = walker.currentNode.textContent!.trim();
        if (!text || /\d/.test(text) || !walker.currentNode.parentElement!.checkVisibility({ visibilityProperty: true })) continue;
        const range = document.createRange();
        range.selectNodeContents(walker.currentNode);
        const box = range.getBoundingClientRect();
        edges[`${root.getAttribute('aria-label') ?? root.getAttribute('data-testid')}: ${text}`] = `${Math.round(box.left - origin)},${Math.round(box.top)}`;
      }
    }
    return edges;
  });
}

async function expectRealNumbers(page: Page, target: typeof PAGES[number], board: Record<string, unknown[]>): Promise<void> {
  const main = page.getByTestId('studio-main');
  await expect(main.getByTestId('first-load-skeleton')).toHaveCount(0, { timeout: 45_000 });
  await expect(main.getByTestId('first-load-failed')).toHaveCount(0);
  // People lists members and has no figure of its own; the token sums of the Team page are on Manage.
  if (target.figure) await expect(page.getByTestId(target.figure).first()).toContainText(/\d/, { timeout: 15_000 });
  else await expect(page.getByTestId('team-chart')).toBeVisible({ timeout: 15_000 });
  if (target.lane) await expect(page.getByTestId(target.figure)).toHaveText(String(board[target.lane].length));
  // The navigation has no retry of its own: the board's next regular read (30 s) brings its counter back.
  await expect(page.getByTestId('studio-nav-count-taskboard')).toHaveText(/\d/, { timeout: 40_000 });
}

async function readBoard(page: Page): Promise<Record<string, unknown[]>> {
  const response = await page.request.get('/api/v1/studio/board?includeLegacyReviewLane=false');
  expect(response.ok()).toBe(true);
  return response.json();
}

for (const target of PAGES) {
  test(`${target.name}: shows skeletons while the answers take 3 s, then the real numbers`, async ({ page }) => {
    test.setTimeout(120_000);
    const board = await readBoard(page);
    let release!: () => void;
    // The answers wait for the look at the page too, so a slow machine cannot end the loading state early.
    const looked = new Promise<void>(resolve => { release = resolve; });
    await page.route('**/api/**', async route => {
      if (isSession(route)) return route.fallback();
      await Promise.all([looked, new Promise(resolve => setTimeout(resolve, DELAY_MS))]);
      return route.continue().catch(() => { /* the page dropped the request */ });
    });
    await page.goto('/' + target.hash);
    await expect(page.getByTestId(target.ready)).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId('studio-attention-trigger')).toBeVisible();
    const main = page.getByTestId('studio-main');
    await expect(main.getByTestId('first-load-skeleton').first()).toBeVisible();
    await expect(main.locator('[data-testid="first-load-skeleton"]:visible')).not.toHaveCount(0);
    await page.waitForTimeout(1_000);
    expect(await claims(page)).toEqual([]);
    await expect(page.locator('[data-testid^="studio-nav-count-"]')).toHaveCount(0);
    const before = await textEdges(page);
    expect(Object.keys(before).length).toBeGreaterThan(15);

    release();
    await expectRealNumbers(page, target, board);
    await expect(page.getByTestId('studio-nav-count-decisions')).toHaveText(/\d/);
    const after = await textEdges(page);
    const moved = Object.keys(before).filter(text => text in after && after[text] !== before[text])
      .map(text => `${text}: ${before[text]} -> ${after[text]}`);
    expect(moved, 'no navigation or header text moves when the counters appear').toEqual([]);
  });

  test(`${target.name}: says that failed answers are not available, and "Try again" brings the real numbers`, async ({ page }) => {
    test.setTimeout(120_000);
    const board = await readBoard(page);
    let failing = true;
    await page.route('**/api/**', route => failing && !isSession(route)
      ? route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"first-load test"}' }) : route.fallback());
    await page.goto('/' + target.hash);
    await expect(page.getByTestId(target.ready)).toBeVisible({ timeout: 30_000 });
    const main = page.getByTestId('studio-main');
    await expect(main.getByText('Not available').first()).toBeVisible({ timeout: 15_000 });
    await dismissDevErrorDialog(page);
    await expect(main.getByRole('button', { name: /^Try again/ }).first()).toBeVisible();
    await expect(main.getByTestId('first-load-skeleton')).toHaveCount(0);
    expect(await claims(page)).toEqual([]);
    if (capture) {
      mkdirSync(join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'first-load', 'failed'), { recursive: true });
      await page.screenshot({ path: join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'first-load', 'failed', `${target.name}-1440-light.png`) });
    }

    failing = false;
    // One retry can bring back several places, so take the first one that is left until none is.
    await expect(async () => {
      const retry = main.getByTestId('first-load-retry').first();
      if (await retry.isVisible()) await retry.click({ timeout: 1_000 });
      await expect(main.getByTestId('first-load-failed')).toHaveCount(0, { timeout: 1_500 });
    }).toPass({ timeout: 45_000 });
    await expectRealNumbers(page, target, board);
  });
}

test('captures the first load of the seven pages', async ({ page }) => {
  test.skip(!capture, 'Set FIRST_LOAD_CAPTURE=before or after to write the review screenshots.');
  test.setTimeout(900_000);
  const folder = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'first-load', capture!);
  mkdirSync(folder, { recursive: true });
  await page.route('**/api/**', route => isSession(route) ? route.fallback() : new Promise<void>(() => { /* held open */ }));
  for (const theme of ['light', 'dark'] as Theme[]) {
    await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
    for (const width of [1280, 1440, 1920]) {
      await page.setViewportSize({ width, height: 900 });
      for (const { name, hash, ready } of PAGES) {
        await page.goto('about:blank');
        await page.goto('/' + hash);
        await expect(page.getByTestId(ready)).toBeVisible({ timeout: 30_000 });
        await setTheme(page, theme);
        await page.waitForTimeout(1_200);
        await page.screenshot({ path: join(folder, `${name}-${width}-${theme}.png`), animations: 'disabled' });
      }
    }
  }
});

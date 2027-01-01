import { expect, test, type Browser, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';
import type { BenchRun } from '../../src/app/features/bench-board/models/bench-run';
import { FIXTURE_RUN_IDS, fixtureBenchRuns } from '../../src/app/features/bench-board/testing/bench-fixtures';

/**
 * AGT-5182: the Benchmark board in the Work group on the isolated demo stack
 * (`npm run e2e` selects the demo profile for studio-shell/increment3-*).
 *
 * `GET /api/bench/runs` answers with the four fixture runs; the screenshot
 * route answers with pictures of a fictional learning app rendered per run,
 * phase and width, so tiles and comparison show real images. The board is
 * captured at 1400 and 390 px in both themes: tiles, scatter and comparison.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5182'), 'bench-board');
const WIDTHS = [1400, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];
const HUES: Readonly<Record<string, number>> = { pilot: 210, 'opus-solo': 150, 'sonnet-mix': 30, 'fable-lean': 280 };

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1400, height: 900 });
});

/** A page of the benchmark app, as a gate screenshot of one run, phase and width would show it. */
async function renderAppShot(browser: Browser, variant: string, phase: string, width: number): Promise<Buffer> {
  const page = await browser.newPage({ viewport: { width, height: width === 390 ? 844 : 900 } });
  const hue = HUES[variant] ?? 200;
  await page.setContent(`<!doctype html><html><body style="margin:0;min-height:100vh;font-family:sans-serif;background:hsl(${hue} 40% 97%)">
    <header style="display:flex;justify-content:space-between;align-items:center;padding:16px 24px;background:hsl(${hue} 55% 35%);color:white">
      <strong style="font-size:22px">Token für Token</strong><span>${phase} · ${variant}</span></header>
    <main style="padding:24px;display:grid;gap:16px;grid-template-columns:${width > 600 ? '2fr 1fr' : '1fr'}">
      <section style="background:white;border-radius:8px;padding:20px;box-shadow:0 1px 3px #0002">
        <h1 style="margin:0 0 8px;font-size:${width > 600 ? 34 : 24}px">Lesson 3: How a model picks the next token</h1>
        <p style="color:#444;line-height:1.5">A language model reads text as tokens and assigns every candidate a probability.</p>
        <div style="height:${width > 600 ? 260 : 180}px;border-radius:6px;background:linear-gradient(135deg,hsl(${hue} 60% 75%),hsl(${hue} 60% 45%))"></div>
      </section>
      <aside style="background:white;border-radius:8px;padding:20px;box-shadow:0 1px 3px #0002">
        <h2 style="margin:0 0 8px">Your progress</h2><p>5 of 8 questions answered</p>
        <div style="height:10px;border-radius:5px;background:#ddd"><div style="width:62%;height:100%;border-radius:5px;background:hsl(${hue} 55% 40%)"></div></div>
      </aside>
    </main></body></html>`);
  const png = await page.screenshot();
  await page.close();
  return png;
}

async function routeBench(page: Page, browser: Browser, runs: BenchRun[]): Promise<void> {
  const cache = new Map<string, Buffer>();
  await page.route(url => url.pathname === '/api/bench/runs', route => route.fulfill({ json: runs }));
  await page.route(url => url.pathname.startsWith('/api/bench/runs/') && url.pathname.includes('/screenshots/'), async route => {
    const [, , , , id, , phase, file] = new URL(route.request().url()).pathname.split('/');
    const run = runs.find(entry => entry.id === id);
    const width = Number(/-(\d+)\.png$/.exec(file)?.[1] ?? 1400);
    if (!run) return route.fulfill({ status: 404, json: { error: 'bench-run-not-found' } });
    const key = `${id}/${phase}/${width}`;
    if (!cache.has(key)) cache.set(key, await renderAppShot(browser, run.variant.id, phase, width));
    return route.fulfill({ contentType: 'image/png', body: cache.get(key)! });
  });
}

async function openBoard(page: Page): Promise<void> {
  await page.goto('/#/benchmark');
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('bench-board')).toBeVisible({ timeout: 30_000 });
}

async function imagesLoaded(page: Page): Promise<void> {
  await expect.poll(() => page.evaluate(() => Array.from(document.querySelectorAll<HTMLImageElement>('[data-testid="bench-board"] img'))
    .every(image => image.complete && image.naturalWidth > 0))).toBe(true);
}

const tile = (page: Page, id: string) => page.locator(`[data-testid="bench-tile"][data-run="${id}"]`);

test('the Benchmark board sits in the Work group and shows tiles, scatter and a comparison of fixture runs', async ({ page, browser }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await routeBench(page, browser, fixtureBenchRuns());
  await page.goto('/#/board');
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  await page.getByTestId('studio-nav-benchmark').click();
  await expect(page.getByTestId('bench-board')).toBeVisible();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/benchmark');
  await expect(page.getByTestId('studio-nav-benchmark')).toHaveAttribute('aria-current', 'page');

  await expect(page.getByTestId('bench-tile')).toHaveCount(4);
  const pilot = tile(page, FIXTURE_RUN_IDS.pilot);
  await expect(pilot.getByTestId('bench-tile-tokens')).toHaveText('9 M');
  await expect(pilot.getByTestId('bench-tile-cost')).toHaveText('$30.63');
  await expect(pilot.getByTestId('bench-tile-time')).toHaveText('3 h 45 min');
  await expect(tile(page, FIXTURE_RUN_IDS.opus).locator('[data-testid="bench-light"][data-light="quality"]')).toHaveAttribute('data-tone', 'danger');
  await imagesLoaded(page);

  await pilot.getByTestId('bench-phase-P3').click();
  await expect(pilot.getByTestId('bench-tile-shot')).toHaveCount(2);
  await imagesLoaded(page);

  const dot = page.locator(`[data-testid="bench-scatter-dot"][data-run="${FIXTURE_RUN_IDS.sonnet}"]`);
  await dot.hover();
  await expect(page.getByTestId('bench-scatter-tip')).toContainText('sonnet-mix');
  await expect(page.getByTestId('bench-scatter-tip')).toContainText(FIXTURE_RUN_IDS.sonnet);
  expect(errors).toEqual([]);
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the board at ${width} px in ${theme}`, async ({ page, browser }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      await routeBench(page, browser, fixtureBenchRuns());
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      await openBoard(page);
      await setTheme(page, theme);
      await imagesLoaded(page);
      const overflow = await page.evaluate(() => {
        const board = document.querySelector<HTMLElement>('[data-testid="bench-board"]')!;
        return board.scrollWidth - board.clientWidth;
      });
      expect(overflow).toBeLessThanOrEqual(0);

      await page.getByTestId('bench-tiles').scrollIntoViewIfNeeded();
      await page.screenshot({ path: resolve(RESULTS, `bench-tiles-${theme}-${width}.png`) });
      await page.getByTestId('bench-scatter').screenshot({ path: resolve(RESULTS, `bench-scatter-${theme}-${width}.png`) });

      await tile(page, FIXTURE_RUN_IDS.opus).getByTestId('bench-phase-P2').click();
      await expect(tile(page, FIXTURE_RUN_IDS.opus).getByTestId('bench-tile-shot')).toHaveCount(2);
      await tile(page, FIXTURE_RUN_IDS.opus).scrollIntoViewIfNeeded();
      await imagesLoaded(page);
      await tile(page, FIXTURE_RUN_IDS.opus).screenshot({ path: resolve(RESULTS, `bench-tile-phase-${theme}-${width}.png`) });

      await tile(page, FIXTURE_RUN_IDS.pilot).getByTestId('bench-tile-compare').click();
      await tile(page, FIXTURE_RUN_IDS.opus).getByTestId('bench-tile-compare').click();
      const compare = page.getByTestId('bench-compare');
      await expect(compare).toBeVisible();
      await expect(page.getByTestId('bench-compare-side')).toHaveCount(2);
      await imagesLoaded(page);
      await compare.evaluate(node => node.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: resolve(RESULTS, `bench-compare-${theme}-${width}.png`) });
      await page.getByTestId('bench-compare-tokens').evaluate(node => node.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: resolve(RESULTS, `bench-compare-tokens-${theme}-${width}.png`) });
      expect(errors).toEqual([]);
    });
  }
}

test('shows the empty state when no run exists', async ({ page, browser }) => {
  await routeBench(page, browser, []);
  await openBoard(page);
  await expect(page.getByTestId('bench-empty')).toContainText('No benchmark runs yet');
  await page.getByTestId('bench-board').screenshot({ path: resolve(RESULTS, 'bench-empty-light-1400.png') });
});

test('keeps long variant names and their focused details inside a crowded plot', async ({ page, browser }) => {
  const fixtures = fixtureBenchRuns();
  const pilot = fixtures.find(run => run.id === FIXTURE_RUN_IDS.pilot)!;
  const opus = fixtures.find(run => run.id === FIXTURE_RUN_IDS.opus)!;
  const runs = Array.from({ length: 16 }, (_, index) => ({
    ...pilot,
    id: String(index).padStart(8, '0') + pilot.id.slice(8),
    variant: { id: index === 0 ? 'extended-performance-evaluation-with-additional-validation-and-reporting' : 'team-' + index },
    phases: pilot.phases!.map(phase => ({
      ...phase,
      screenshots: [],
      checks: phase.checks?.slice(0, index % 4),
      tokens: phase.tokens?.map(token => ({ ...token, input: token.input * index, output: 0, cache: 0 })),
    })),
  }));
  const interrupted = {
    ...opus,
    phases: opus.phases!.map(phase => phase.id === 'P2'
      ? { ...phase, screenshots: phase.screenshots!.filter(shot => shot.width === 390) } : phase),
  };
  await routeBench(page, browser, [interrupted, ...runs]);
  await openBoard(page);
  await imagesLoaded(page);
  const partialTile = tile(page, opus.id);
  await expect(partialTile.getByTestId('bench-tile-latest')).toHaveText('Latest: P1 at 1400 px');
  await expect(partialTile.getByTestId('bench-tile-shot')).toHaveCount(1);
  const chart = page.getByTestId('bench-scatter');
  const dots = chart.getByTestId('bench-scatter-dot');
  await expect(dots).toHaveCount(17);
  for (const width of [390, 1400]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of THEMES) {
      await setTheme(page, theme);
      await dots.nth(1).focus();
      const tip = chart.getByTestId('bench-scatter-tip');
      await expect(tip).toContainText(runs[0].variant.id);
      const firstLabel = dots.nth(1).getByText(runs[0].variant.id, { exact: true });
      const shortLabel = dots.nth(5).getByText(runs[4].variant.id, { exact: true });
      await test.step('show a complete short name or at least eight characters before the ellipsis', async () => {
        if (width === 390) {
          await expect(firstLabel).toBeHidden();
          await expect(shortLabel).toBeHidden();
          await expect(dots.nth(1)).toHaveAccessibleName(new RegExp(runs[0].variant.id));
          return;
        }
        await expect(shortLabel).toBeVisible();
        expect(await shortLabel.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
        await expect(firstLabel).toBeVisible();
        // The first and fifth dots both have zero passed checks.
        const first = await firstLabel.boundingBox();
        const neighbor = await dots.nth(5).boundingBox();
        expect(first!.x + first!.width).toBeLessThanOrEqual(neighbor!.x);
      });
      await test.step('keep zero-check labels above the baseline and both zeros outside the focus ring', async () => {
        const plot = chart.getByTestId('bench-scatter-plot');
        const baseline = await plot.evaluate(node => node.getBoundingClientRect().top + node.clientHeight);
        for (const index of [0, 4, 8, 12]) {
          const label = dots.nth(index + 1).getByText(runs[index].variant.id, { exact: true });
          if (await label.isVisible()) {
            const box = await label.boundingBox();
            expect(box!.y + box!.height).toBeLessThan(baseline);
          }
        }
        const origin = await dots.nth(1).boundingBox();
        const zeros = await plot.getByText('0', { exact: true }).evaluateAll(nodes =>
          nodes.map(node => node.getBoundingClientRect()));
        expect(zeros).toHaveLength(2);
        for (const tick of zeros) {
          expect(tick.right < origin!.x - 2 || tick.top > origin!.y + origin!.height + 2).toBe(true);
        }
      });
      const bounds = await chart.boundingBox();
      const box = await tip.boundingBox();
      expect(box!.x).toBeGreaterThanOrEqual(bounds!.x);
      expect(box!.x + box!.width).toBeLessThanOrEqual(bounds!.x + bounds!.width);
      expect.soft(await chart.evaluate(node => node.scrollWidth - node.clientWidth)).toBeLessThanOrEqual(1);
      expect.soft(await tip.evaluate(node => node.scrollWidth - node.clientWidth)).toBeLessThanOrEqual(1);
      if (width === 1400) await dots.nth(1).blur();
      await chart.screenshot({ path: resolve(RESULTS, `scatter-${width}-${theme}.png`) });
      await partialTile.screenshot({ path: resolve(RESULTS, `capture-${width}-${theme}.png`) });
    }
  }
  await test.step('hide the long name when resizing leaves room for only seven characters', async () => {
    const label = dots.nth(1).getByText(runs[0].variant.id, { exact: true });
    const minimum = await label.evaluate(node => {
      const context = document.createElement('canvas').getContext('2d')!;
      const style = getComputedStyle(node);
      context.font = `${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
      return context.measureText('extended…').width;
    });
    await label.evaluate((node, width) => { node.style.maxWidth = `${width - 1}px`; }, minimum);
    await expect(label).toBeHidden();
    await label.evaluate((node, width) => { node.style.maxWidth = `${width + 1}px`; }, minimum);
    await expect(label).toBeVisible();
  });
});

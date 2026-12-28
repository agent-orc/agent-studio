import { expect, test, type Page } from '@playwright/test';
import { execFile } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import type { AddressInfo } from 'node:net';
import path from 'node:path';
import { promisify } from 'node:util';
import { setTheme } from '../helpers/theme';

/**
 * The nine forms of the report widgets (AGT-5604) on a page that exists only
 * for this spec (`src/mockups/report-widgets`). The spec builds the page
 * itself, so it always tests the sources of this checkout.
 */
const FRONTEND = path.resolve(__dirname, '..', '..');
const PAGE = path.join(FRONTEND, 'dist', 'report-widgets-mockup', 'browser');
const RESULTS = path.join(process.env['JOB_RESULTS_DIR']?.trim() || path.join(FRONTEND, 'test-results'), 'report-widgets');
const FORMS = ['columns', 'line', 'bars', 'meter', 'grid', 'runs', 'parts', 'deadlines', 'list'];
const TYPES: Record<string, string> = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.woff2': 'font/woff2' };

let server: http.Server;
let base: string;
let errors: string[];

test.beforeAll(async () => {
  test.setTimeout(300_000);
  await promisify(execFile)(process.execPath, ['node_modules/@angular/cli/bin/ng.js', 'build', 'report-widgets-mockup', '--configuration', 'development'],
    { cwd: FRONTEND, env: { ...process.env, NG_CLI_ANALYTICS: 'false' }, maxBuffer: 16 * 1024 * 1024 });
  fs.mkdirSync(RESULTS, { recursive: true });
  server = http.createServer((request, response) => {
    const name = new URL(request.url ?? '/', 'http://localhost').pathname;
    const file = path.join(PAGE, name === '/' ? 'index.html' : path.normalize(name));
    if (!file.startsWith(PAGE) || !fs.existsSync(file)) { response.writeHead(404).end(); return; }
    response.setHeader('Content-Type', TYPES[path.extname(file)] ?? 'application/octet-stream');
    fs.createReadStream(file).pipe(response);
  });
  await new Promise<void>(resolve => server.listen(0, '127.0.0.1', resolve));
  base = `http://127.0.0.1:${(server.address() as AddressInfo).port}/`;
});

test.afterAll(async () => {
  if (server) await new Promise(resolve => server.close(resolve));
});

test.beforeEach(({ page }) => {
  errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
});

test.afterEach(() => expect(errors).toEqual([]));

async function open(page: Page, width: number, data = ''): Promise<void> {
  await page.setViewportSize({ width, height: 900 });
  await page.goto(`${base}${data && `?data=${data}`}`);
  await expect(page.getByTestId('report-widget-columns')).toBeVisible();
  await page.evaluate(() => document.fonts.ready);
}

/** Texts of a chart that touch each other or leave the chart. */
function collisions(page: Page): Promise<string[]> {
  return page.evaluate(() => [...document.querySelectorAll('app-report-chart')].flatMap(chart => {
    const outer = chart.getBoundingClientRect();
    const texts = [...chart.querySelectorAll('[data-chart-text]')].map(node => ({ text: node.textContent?.trim(), box: node.getBoundingClientRect() }));
    const name = chart.getAttribute('data-form');
    return texts.flatMap(({ text, box }, index) => [
      ...(box.left < outer.left - 1 || box.right > outer.right + 1 ? [`${name}: "${text}" leaves the chart`] : []),
      ...texts.slice(index + 1).filter(other => box.left < other.box.right - 0.5 && other.box.left < box.right - 0.5
        && box.top < other.box.bottom - 2.5 && other.box.top < box.bottom - 2.5).map(other => `${name}: "${text}" on "${other.text}"`),
    ]);
  }));
}

const overflow = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);

test('shows every form small and large, and the table has the values of the chart', async ({ page }) => {
  await open(page, 1440);
  for (const form of FORMS) {
    const card = page.getByTestId(`report-widget-${form}`);
    const small = page.getByTestId(`tile-${form}`).getByRole('group').getByRole('group');
    const large = card.getByRole('group');
    await expect(small).toHaveAttribute('data-form', form);
    await expect(large).toHaveAttribute('data-form', form);
    const spoken = await large.getAttribute('aria-label');
    expect(spoken).toMatch(/^.+: .+, .+$/);
    await expect(small).toHaveAttribute('aria-label', spoken!);

    const drawn = await large.getByRole('img').evaluateAll(marks => marks.map(mark => mark.getAttribute('aria-label')));
    expect(drawn.length).toBeGreaterThan(0);
    await card.getByRole('button', { name: 'Table', exact: true }).click();
    await expect(large).toHaveCount(0);
    await expect(card.getByRole('table', { name: spoken!, exact: true })).toBeVisible();
    const rows = await card.getByRole('row').evaluateAll(list => list.map(row => [...row.children].map(cell => cell.textContent)));
    if (form === 'grid') expect(drawn).toEqual([rows.map(([label, value]) => `${value} ${label!.toLowerCase()}`).join(', ')]);
    else expect(rows.map(cells => cells.join(', ')).slice(0, drawn.length)).toEqual(drawn);
    await card.getByRole('button', { name: 'Chart', exact: true }).click();
    await expect(large).toBeVisible();
  }
});

test('shows a value on hover, on keyboard focus and on touch', async ({ page, browser }) => {
  await open(page, 1440);
  const columns = page.getByTestId('report-widget-columns').getByRole('img');
  const tooltip = page.getByRole('tooltip');
  await columns.nth(1).hover();
  await expect(tooltip).toHaveText('17\n14 cards\nBefore');
  await page.mouse.move(0, 0);
  await expect(tooltip).toHaveCount(0);

  await page.getByTestId('report-widget-columns').getByRole('link').focus();
  await page.keyboard.press('Tab');
  await expect(columns.nth(0)).toBeFocused();
  await expect(tooltip).toHaveText('16\n9 cards\nBefore');
  await page.keyboard.press('End');
  await expect(columns.nth(8)).toBeFocused();
  await expect(tooltip).toHaveText('24\n12 cards\nThis week');
  await page.keyboard.press('Tab');
  await expect(columns.nth(8)).not.toBeFocused();

  const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });
  const touch = await phone.newPage();
  await open(touch, 390);
  await touch.getByTestId('report-widget-line').getByRole('img').nth(4).tap();
  await expect(touch.getByRole('tooltip')).toHaveText('Fri\n66 % expected\nLast week 78 %');
  await phone.close();
});

test('names at most seven columns on a phone and all nine on a wide screen', async ({ page }) => {
  await open(page, 390);
  const axis = page.getByTestId('report-widget-columns').locator('[data-chart-axis]');
  await expect(axis).toHaveText(['16', '18', '20', '22', '24']);
  await open(page, 760);
  await expect(axis).toHaveCount(9);
});

for (const data of ['', 'one', 'zero', 'largest', 'not-measured']) {
  test(`keeps texts apart and the page in its width: ${data || 'ordinary data'}`, async ({ page }) => {
    for (const width of [1440, 760, 390]) {
      await open(page, width, data);
      expect(await overflow(page), `${width} px`).toBeLessThanOrEqual(0);
      expect(await collisions(page), `${width} px`).toEqual([]);
      if (data === 'not-measured') {
        await expect(page.getByRole('img')).toHaveCount(0);
        await expect(page.getByText('Not measured')).toHaveCount(18);
        await expect(page.getByText('The nightly run has not finished.')).toHaveCount(18);
      } else await expect(page.locator('app-report-chart')).toHaveCount(18);
      if (width === 760) continue;
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: path.join(RESULTS, `${data || 'ordinary'}-${width}-${theme}.png`), fullPage: true, animations: 'disabled' });
      }
    }
  });
}

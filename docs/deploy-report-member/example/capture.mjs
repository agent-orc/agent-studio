// Captures the example report and runs axe-core on it, in light and dark.
//   node docs/deploy-report-member/example/capture.mjs
// Writes ../assets/*.png and ../assets/example-checks.json. Playwright and
// axe-core come from frontend/node_modules; the pages load nothing else.
import { createRequire } from 'node:module';
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const require = createRequire(resolve(dir, '../../../frontend/package.json'));
const { chromium } = require('playwright-core');
const axeSource = readFileSync(require.resolve('axe-core/axe.min.js'), 'utf8');
const assets = resolve(dir, '../assets');

const SHOTS = [
  { name: 'example-report-full', page: 'index.html', width: 1280, full: true, themes: ['light', 'dark'], axe: true },
  { name: 'example-report-phone', page: 'index.html', width: 390, height: 1600, themes: ['light', 'dark'], axe: false },
  { name: 'example-report-facts-only', page: 'facts-only.html', width: 1280, height: 1100, themes: ['light', 'dark'], axe: true },
];
const browser = await chromium.launch({ args: ['--disable-gpu'] });
const results = { capturedAt: new Date().toISOString(), pages: ['docs/deploy-report-member/example/index.html', 'docs/deploy-report-member/example/facts-only.html'], requests: [], pageErrors: [], shots: [], axe: [] };
for (const shot of SHOTS) for (const theme of shot.themes) {
  const page = await browser.newPage({ viewport: { width: shot.width, height: shot.height || 900 }, deviceScaleFactor: shot.width < 700 ? 2 : 1, colorScheme: theme, reducedMotion: 'reduce' });
  page.on('request', r => { if (!r.url().startsWith('file:')) results.requests.push(r.url()); });
  page.on('pageerror', e => results.pageErrors.push(String(e)));
  await page.goto(pathToFileURL(resolve(dir, shot.page)).href);
  await page.waitForSelector('.section');
  const file = `${shot.name}-${theme}.png`;
  await page.screenshot({ path: resolve(assets, file), fullPage: !!shot.full });
  results.shots.push(file);
  if (shot.axe) {
    await page.addScriptTag({ content: axeSource });
    const r = await page.evaluate(() => window.axe.run(document, { runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa'] } }));
    results.axe.push({ page: shot.page, theme, violations: r.violations.map(v => ({ id: v.id, impact: v.impact, nodes: v.nodes.length })), passes: r.passes.length });
  }
  await page.close();
}
await browser.close();
writeFileSync(resolve(assets, 'example-checks.json'), JSON.stringify(results, null, 1) + '\n');
console.log(JSON.stringify({ shots: results.shots.length, requests: results.requests.length, pageErrors: results.pageErrors, axe: results.axe }, null, 1));

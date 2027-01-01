// Captures the example view and runs axe-core on it, in light and dark.
//   node docs/agent-maintained-views/example/capture.mjs
// Writes ../assets/*.png and ../assets/example-checks.json. Playwright and
// axe-core come from frontend/node_modules; the page loads nothing else.
import { createRequire } from 'node:module';
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const require = createRequire(resolve(dir, '../../../frontend/package.json'));
const { chromium } = require('playwright-core');
const axeSource = readFileSync(require.resolve('axe-core/axe.min.js'), 'utf8');
const page0 = pathToFileURL(resolve(dir, 'index.html')).href;
const assets = resolve(dir, '../assets');

const SHOTS = [
  { name: 'example-next-deploy-alternative', mode: 'alternative', width: 1280, full: true },
  { name: 'example-next-deploy-compare', mode: 'compare', width: 1440, full: false, height: 980 },
  { name: 'example-next-deploy-phone', mode: 'alternative', width: 390, full: false, height: 1500 },
];
const browser = await chromium.launch({ args: ['--disable-gpu'] });
const results = { capturedAt: new Date().toISOString(), page: 'docs/agent-maintained-views/example/index.html', requests: [], pageErrors: [], shots: [], axe: [] };
for (const shot of SHOTS) for (const theme of ['light', 'dark']) {
  const page = await browser.newPage({ viewport: { width: shot.width, height: shot.height || 900 }, deviceScaleFactor: shot.width < 700 ? 2 : 1, colorScheme: theme, reducedMotion: 'reduce' });
  page.on('request', r => { if (!r.url().startsWith('file:')) results.requests.push(r.url()); });
  page.on('pageerror', e => results.pageErrors.push(String(e)));
  await page.goto(`${page0}#mode=${shot.mode}`);
  await page.waitForSelector('.panel');
  if (shot.full) await page.addStyleTag({ content: '.feedback { position: static; } .stage { padding-bottom: 24px; }' });
  const file = `${shot.name}-${theme}.png`;
  await page.screenshot({ path: resolve(assets, file), fullPage: shot.full });
  results.shots.push(file);
  if (shot.width !== 390) {
    await page.addScriptTag({ content: axeSource });
    const r = await page.evaluate(() => window.axe.run(document, { runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa'] } }));
    results.axe.push({ mode: shot.mode, theme, violations: r.violations.map(v => ({ id: v.id, impact: v.impact, nodes: v.nodes.length })), passes: r.passes.length });
  }
  await page.close();
}
await browser.close();
writeFileSync(resolve(assets, 'example-checks.json'), JSON.stringify(results, null, 1) + '\n');
console.log(JSON.stringify({ shots: results.shots.length, requests: results.requests.length, pageErrors: results.pageErrors, axe: results.axe }, null, 1));

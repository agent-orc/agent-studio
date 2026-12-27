// Captures the example with Playwright and checks it with axe-core, light and dark, at 1440 and 390 px.
//   node docs/studio-sub-apps/example/capture.mjs [output directory]
// Writes *.png and example-checks.json, by default into ../assets. Playwright and axe-core come from frontend/node_modules.
import { createRequire } from 'node:module';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const require = createRequire(resolve(dir, '../../../frontend/package.json'));
const { chromium } = require('playwright-core');
const axe = readFileSync(require.resolve('axe-core/axe.min.js'), 'utf8');
// Studio ships this font; the page itself loads none and falls back to the system font.
const inter = readFileSync(resolve(dir, '../../../frontend/src/assets/fonts/inter/inter-latin-wght-normal.woff2')).toString('base64');
const url = pathToFileURL(resolve(dir, 'index.html')).href;
const out = resolve(process.argv[2] ?? resolve(dir, '../assets'));
mkdirSync(out, { recursive: true });

const PICKS = 'pick=order0,release0,disk0,restore0';
const SHOTS = [
  { name: 'start', hash: 'page=all' },
  // The question is answered by a tap, as a person does it.
  { name: 'member-evidence', hash: 'page=casey&depth=Evidence', tap: '[data-question="0"]' },
  { name: 'minutes', hash: `page=minutes&${PICKS}` },
  { name: 'member-stale', hash: 'page=riley' },
  { name: 'member-failed', hash: 'page=riley&failed=riley' },
];
const result = { page: 'docs/studio-sub-apps/example/index.html', shots: [], requests: [], errors: [], overflow: [], smallTargets: [], axe: [] };
const browser = await chromium.launch();
async function capture(shot, width, theme) {
  const page = await browser.newPage({ viewport: { width, height: width === 390 ? 844 : 900 }, colorScheme: theme, reducedMotion: 'reduce', deviceScaleFactor: 1 });
  page.on('request', r => { if (!/^(file|data):/.test(r.url())) result.requests.push(r.url()); });
  page.on('pageerror', e => result.errors.push(String(e)));
  page.on('console', m => { if (m.type() === 'error') result.errors.push(m.text()); });
  await page.goto(`${url}#${shot.hash}`);
  await page.waitForSelector('main');
  await page.addStyleTag({ content: `@font-face { font-family: Inter; font-weight: 100 900; src: url(data:font/woff2;base64,${inter}) format('woff2'); }` });
  await page.evaluate(() => document.fonts.load('700 20px Inter'));
  if (shot.tap) await page.click(shot.tap);
  await page.evaluate(() => Promise.all([...document.images].map(i => i.decode())));
  const file = `example-${shot.name}-${width}-${theme}.png`;
  const over = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  if (over > 0) result.overflow.push(`${file}: ${over} px`);
  if (width === 390) result.smallTargets.push(...await page.evaluate(() => [...document.querySelectorAll('button, input[type=text]')]
    .filter(e => { const r = e.getBoundingClientRect(); return r.width && (r.height < 44 || r.width < 40); }).map(e => e.textContent || e.placeholder)));
  // A fixed bar would cover the middle of a full-page picture; it stands at the end of the page instead.
  await page.evaluate(() => { document.activeElement?.blur(); window.scrollTo(0, 0); });
  await page.addScriptTag({ content: axe });
  const report = await page.evaluate(() => window.axe.run(document, { runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa'] } }));
  result.axe.push({ shot: file, violations: report.violations.map(v => ({ id: v.id, nodes: v.nodes.map(n => n.target.join(' ')).slice(0, 4) })) });
  await page.setViewportSize({ width, height: Math.max(width === 390 ? 844 : 900, await page.evaluate(() => document.documentElement.scrollHeight)) });
  await page.screenshot({ path: resolve(out, file) });
  result.shots.push(file);
  await page.close();
}
// Width and theme run side by side, the shots of one combination one after the other.
await Promise.all([1440, 390].flatMap(width => ['light', 'dark'].map(async theme => { for (const shot of SHOTS) await capture(shot, width, theme); })));
// One walk through the round as a person does it, on the phone.
const walk = await browser.newPage({ viewport: { width: 390, height: 844 }, reducedMotion: 'reduce' });
walk.on('pageerror', e => result.errors.push(String(e)));
await walk.goto(url);
await walk.click('#start');
for (const member of ['order', 'release', 'disk', 'restore', null, null]) {
  if (member) await walk.click(`[data-pick="${member}0"]`);
  else await walk.fill('.own input', 'Is this true?').then(() => walk.press('.own input', 'Enter'));
  await walk.click('#next');
}
await walk.click('#send');
await walk.click('#factor');
result.walk = await walk.textContent('main h2') === 'All sent. Have a good day.' ? 'passed' : 'failed';
await browser.close();
result.shots.sort();
result.axe.sort((a, b) => a.shot.localeCompare(b.shot));
result.smallTargets = [...new Set(result.smallTargets)];
writeFileSync(resolve(out, 'example-checks.json'), JSON.stringify(result, null, 1) + '\n');
const bad = result.axe.filter(a => a.violations.length);
console.log(JSON.stringify({ shots: result.shots.length, requests: result.requests.length, errors: result.errors, overflow: result.overflow, smallTargets: result.smallTargets, axe: bad }, null, 1));
process.exit(result.walk !== 'passed' ? 1 : result.requests.length + result.errors.length + result.overflow.length + bad.length ? 1 : 0);

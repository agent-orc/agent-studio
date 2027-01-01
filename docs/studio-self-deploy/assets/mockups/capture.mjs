// Captures the mockups at 1440 px and 390 px in light and dark.
// Run from the repository root: node docs/studio-self-deploy/assets/mockups/capture.mjs
import { createRequire } from 'node:module';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
const here = dirname(fileURLToPath(import.meta.url));
const { chromium } = createRequire(resolve(here, '../../../../frontend/package.json'))('@playwright/test');
const browser = await chromium.launch();
let bad = 0;
await Promise.all(['light', 'dark'].flatMap(theme => [1440, 390].flatMap(width => ['progress', 'back'].map(async state => {
  const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: theme, deviceScaleFactor: 1 });
  page.on('console', m => { if (m.type() === 'error') { bad++; console.log(m.text()); } });
  page.on('pageerror', e => { bad++; console.log(String(e)); });
  await page.goto(`${pathToFileURL(join(here, 'studio-version.html'))}?state=${state}`);
  const over = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  if (over > 0) { bad++; console.log(`overflow ${over}px ${state} ${width}`); }
  await page.screenshot({ path: join(here, '..', `studio-version-${state}-${theme}-${width}.png`), fullPage: true });
}))));
await browser.close();
console.log(bad ? `${bad} issue(s)` : '8 captures, no overflow, no console error');
process.exitCode = bad ? 1 : 0;

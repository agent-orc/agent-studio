// Renders the Increment 3 prototype views named in docs/design/reference/routes.json
// into docs/design/reference/<view>-<theme>.png at the mapped viewport, in light
// and dark (AGT-5041). The visual review attaches them as reference images.
// Usage: node scripts/render-design-references.mjs [view ...]
import { chromium } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { fileURLToPath, pathToFileURL } from 'node:url';

const repo = fileURLToPath(new URL('../../', import.meta.url));
const referenceDir = `${repo}docs/design/reference`;
const map = JSON.parse(readFileSync(`${referenceDir}/routes.json`, 'utf8'));
const only = new Set(process.argv.slice(2));
const views = map.views.filter(view => only.size === 0 || only.has(view.view));
if (views.length === 0) {
  console.error(`no view matches ${[...only].join(', ')}`);
  process.exit(2);
}

const source = pathToFileURL(`${repo}${map.source}`).href;
const browser = await chromium.launch();
try {
  for (const theme of ['light', 'dark']) {
    const page = await browser.newPage({ viewport: { width: map.width, height: map.height }, deviceScaleFactor: 1 });
    // Prototype notes are review aids, not part of the reference look (DR-28).
    await page.addInitScript(() => localStorage.setItem('agt-proto-notes', '0'));
    for (const view of views) {
      await page.goto(`${source}${view.prototype}`, { waitUntil: 'load' });
      await page.reload({ waitUntil: 'load' });
      const current = await page.locator('html').getAttribute('data-theme');
      if (current !== theme) await page.click('#themeToggleBtn');
      await page.waitForFunction(t => document.documentElement.getAttribute('data-theme') === t, theme);
      await page.evaluate(() => document.fonts.ready);
      await page.waitForTimeout(300);
      const path = `${referenceDir}/${view.view}-${theme}.png`;
      await page.screenshot({ path, animations: 'disabled' });
      console.log(`rendered ${path}`);
    }
    await page.close();
  }
} finally {
  await browser.close();
}

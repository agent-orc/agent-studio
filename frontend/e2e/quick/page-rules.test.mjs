import assert from 'node:assert/strict';
import { after, before, test } from 'node:test';
import { chromium } from '@playwright/test';
import { watchPage } from './page-rules.mjs';

let browser;
before(async () => { browser = await chromium.launch(); });
after(async () => { await browser.close(); });

for (const [name, html, failure] of [
  ['clean page', '<main>Studio</main>', null],
  ['console error', '<script>console.error("broken shell")</script>', /broken shell/],
  ['uncaught exception', '<script>throw Error("broken component")</script>', /broken component/],
  ['failed script', '<script src="/app.js"></script>', /ERR_FAILED.*app\.js/],
  ['missing style', '<link rel="stylesheet" href="/app.css">', /HTTP 404 .*app\.css/],
  ['overflow', '<main style="width:420px">Wide</main>', /exceeds viewport 390px/],
]) {
  test(name, async t => {
    const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
    t.after(() => page.close());
    const check = watchPage(page);
    await page.route('http://fixture.test/', route => route.fulfill({ contentType: 'text/html', body: html }));
    await page.route('**/app.js', route => route.abort());
    await page.route('**/app.css', route => route.fulfill({ status: 404 }));
    await page.goto('http://fixture.test/');
    if (failure) await assert.rejects(check, failure);
    else await check();
  });
}

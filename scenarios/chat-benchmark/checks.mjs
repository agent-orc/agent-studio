import { htmlAnswer } from './common.mjs';

// Render generated HTML in an isolated browser context with network and script execution disabled.
export async function checkAnswer(browser, scenario, text, artifactHtml = null) {
  const html = artifactHtml ?? htmlAnswer(text);
  const checks = {};
  if (scenario.checks.includes('html')) checks.html = Boolean(html);
  if (!html) {
    for (const key of scenario.checks.filter(key => key !== 'html')) checks[key] = false;
    return checks;
  }
  const context = await browser.newContext({ javaScriptEnabled: false, offline: true });
  try {
    const page = await context.newPage();
    await page.setContent(html);
    for (const key of scenario.checks) {
      switch (key) {
        case 'start': checks.start = await page.getByRole('button', { name: /start/i }).count() > 0; break;
        case 'pause': checks.pause = await page.getByRole('button', { name: /pause/i }).count() > 0; break;
        case 'default25': checks.default25 = /\b25:00\b|\b25\s*(?:minutes|min)\b/i.test(await page.locator('body').innerText()); break;
        case 'readmeTable': checks.readmeTable = await page.getByRole('row').filter({ hasText: 'README.md' }).filter({ has: page.getByRole('cell').filter({ hasText: /\d/ }) }).count() > 0
            && await page.getByRole('columnheader', { name: /size/i }).count() > 0; break;
        case 'darkBlue': checks.darkBlue = await page.locator('body').evaluate(body => {
          const colors = [body, document.documentElement, ...body.children].map(element => getComputedStyle(element).backgroundColor);
          return colors.some(color => {
            const [r, g, b, a = 1] = color.match(/[\d.]+/g).map(Number);
            return a > 0.9 && b > r + 20 && b > g + 10 && b <= 150 && r < 80 && g < 100;
          });
        }); break;
      }
    }
    return checks;
  } finally { await context.close(); }
}

import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { setSettledTheme } from '../helpers/theme';

/**
 * AGT-5570: while a quick change is live, the interface runs another commit than
 * the server. The live state (desktop) and the More panel (phone) show both.
 * PW_PICTURE_STAGE=before only takes the pictures, from a build without this change.
 */
const SERVER = 'b7c41d9e0f'.repeat(4);
const INTERFACE = '3fa92c61d8'.repeat(4);
const BOTH = `Interface ${INTERFACE.slice(0, 9)}, server ${SERVER.slice(0, 9)}`;
const STAGE = process.env['PW_PICTURE_STAGE'] === 'before' ? 'before' : 'after';

async function open(page: Page, width: number, interfaceCommit: string | null) {
  await page.route('**/api/develop-states', route => route.fulfill({ json: [] }));
  await page.route('**/api/system/version', route => route.fulfill({ json: {
    version: '0.9.5', commit: SERVER, tag: 'v0.9.5', deployedAt: '2026-12-27T08:30:00Z', interfaceCommit } }));
  await page.setViewportSize({ width, height: 844 });
  await page.goto('/');
  await page.getByTestId(width < 768 ? 'studio-topbar-more' : 'studio-live-deploy').click();
  return page.getByTestId(width < 768 ? 'studio-live-deploy' : 'studio-live-commit');
}

for (const width of [1440, 390, 360, 320]) {
  test(`the version display names the commits of interface and server at ${width} px`, async ({ page }) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    const display = await open(page, width, INTERFACE);
    await expect(display).toBeVisible();
    if (STAGE === 'after') await expect(display).toContainText(BOTH);
    const box = (await display.boundingBox())!;
    expect(box.x).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width).toBeLessThanOrEqual(width);
    // Nothing is cut off, also where the text needs a second line.
    expect(await display.evaluate(element => [element, ...element.querySelectorAll('*')]
      .every(part => part.scrollWidth <= part.clientWidth || getComputedStyle(part).display === 'inline'))).toBe(true);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      if (!process.env['JOB_RESULTS_DIR']) continue;
      const folder = join(process.env['JOB_RESULTS_DIR'], 'version');
      mkdirSync(folder, { recursive: true });
      await page.screenshot({ path: join(folder, `${STAGE}-${width}-${theme}.png`), animations: 'disabled' });
    }
    expect(errors).toEqual([]);
  });
}

test('one commit is shown while the interface belongs to the server', async ({ page }) => {
  await expect(await open(page, 1440, null)).toHaveText(SERVER.slice(0, 12));
});

import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setThemeThroughControl } from '../helpers/theme';

const results = resolve(process.env.JOB_RESULTS_DIR ?? 'test-results', 'shell-parity');
const prototype = pathToFileURL(resolve(__dirname, '../../../docs/design/prototype-inc3/index.html')).href;

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', video: 'off', trace: 'off' });

test.beforeEach(() => {
  test.skip(process.env.PW_PREBUILT !== '1' || process.env.PW_E2E_PROFILE !== 'demo',
    'Uses the isolated demo stack.');
  mkdirSync(results, { recursive: true });
});

test('counts the inventories reached by the sidebar and shows compact weekly quota', async ({ page }) => {
  const inventories = [
    { item: 'documents', path: /\/api\/workbenches$/ },
    { item: 'goals', path: /\/api\/projects\/[^/]+\/goals$/ },
    { item: 'instructions', path: /\/api\/admin\/instructions$/ },
  ].map(({ item, path }) => ({
    item,
    response: page.waitForResponse(response => response.ok() && path.test(new URL(response.url()).pathname)),
  }));
  await page.goto('/#/overview');
  for (const { item, response } of inventories) {
    const data = await (await response).json() as { items: unknown[] };
    await expect(page.getByTestId(`studio-nav-count-${item}`)).toHaveText(String(data.items.length));
  }
  await expect(page.getByTestId('studio-nav-count-taskboard')).toHaveText('17');
  const sidebar = page.getByTestId('studio-sidebar');
  await expect(sidebar.getByRole('link', { name: /Handbook/ })).toHaveAttribute('href', /\/docs\/start\/README\.md$/);
  await expect(page.getByTestId('footer-weekly-quota')).toBeVisible();
  for (const provider of ['claude', 'codex']) {
    const chip = page.getByTestId(`footer-usage-${provider}`).first();
    await expect(chip.locator('.statusbar__weekly-value')).toHaveText(/^\d+(\.\d+)?%$/);
    await expect(chip.locator('.statusbar__account-detail')).toBeHidden();
    const fits = await chip.evaluate(element => element.getBoundingClientRect().right <= innerWidth);
    expect(fits).toBe(true);
  }
});

test('leaving a docked conversation restores the full content width', async ({ page }) => {
  await page.goto('/#/overview');
  const main = page.getByTestId('studio-body');
  const width = (await main.boundingBox())!.width;
  const panel = page.getByTestId('orch-side-sheet');
  const toggle = page.getByTestId('orch-side-sheet-toggle');
  await toggle.click();
  await expect(panel).toBeVisible();

  await page.getByTestId('studio-nav-documents').click();
  await expect(page.getByTestId('document-board')).toBeVisible();
  await expect(panel).toBeHidden();
  await expect.poll(async () => (await main.boundingBox())!.width).toBe(width);

  await page.getByTestId('studio-nav-chat').click();
  await expect(page.getByRole('heading', { name: 'Chat', exact: true })).toBeVisible();
  await expect(page.getByTestId('chat-thread')).toBeVisible();
  await page.getByTestId('chat-tab-archived').click();
  await expect(page.getByTestId('chat-tab-archived')).toHaveAttribute('aria-selected', 'true');
  await expect(panel).toBeHidden();

  await page.goBack();
  await expect(page.getByTestId('document-board')).toBeVisible();
  await expect(toggle).toHaveAttribute('aria-pressed', 'false');
  await expect.poll(async () => (await main.boundingBox())!.width).toBe(width);
});

for (const theme of ['light', 'dark'] as const) {
  test(`captures Style system and Chat beside Increment 3 in ${theme}`, async ({ page, context }, testInfo) => {
    const errors: string[] = [];
    page.on('pageerror', failure => errors.push(failure.message));
    await page.goto('/#/overview');
    await setThemeThroughControl(page, theme === 'light' ? 'dark' : 'light');
    await page.getByTestId('studio-nav-style-system').click();
    await expect(page).toHaveURL(/#\/style-system$/);
    await page.getByRole('button', { name: `Preview ${theme} mode` }).click();
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
    await expect(page.getByRole('region', { name: 'Semantic tokens' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Badge grammar' })).toBeVisible();
    await expect(page.getByRole('table', { name: /Hard rules audit/ }).locator('tbody tr')).toHaveCount(8);

    await page.reload();
    await expect(page.getByTestId('studio-nav-style-system')).toHaveAttribute('aria-current', 'page');
    await expect(page.getByRole('heading', { name: 'Style system', exact: true })).toBeVisible();
    await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);

    const reference = await context.newPage();
    for (const view of ['style-system', 'chat']) {
      if (view === 'chat') {
        await page.getByTestId('studio-nav-chat').click();
        await expect(page.getByTestId('chat-thread-list')).toBeVisible();
        await expect(page.getByText('Loading conversations…')).toBeHidden();
      }
      await reference.goto(`${prototype}#${view}`);
      const referenceHtml = reference.locator('html');
      if (await referenceHtml.getAttribute('data-theme') !== theme) {
        await reference.locator('#themeToggleBtn').click();
        // The reference theme switch paints tokens without re-rendering route copy.
        await reference.evaluate(() => window.dispatchEvent(new Event('hashchange')));
      }
      await expect(referenceHtml).toHaveAttribute('data-theme', theme);
      await capture(page, `studio-${view}-${theme}`);
      await capture(reference, `prototype-${view}-${theme}`);
    }
    await page.setViewportSize({ width: 1024, height: 900 });
    await expect(page.getByTestId('chat-tab-archived')).toBeInViewport();
    await page.goto('/#/style-system');
    await expect(page.getByRole('heading', { name: 'Style system', exact: true })).toBeVisible();
    await expect(page.getByRole('button', { name: /Preview .* mode/ })).toBeInViewport();

    await page.setViewportSize({ width: 390, height: 844 });
    await capture(page, `studio-style-system-${theme}`, '390x844');
    await page.goto('/#/chat');
    await expect(page.getByTestId('chat-thread')).toBeVisible();
    await capture(page, `studio-chat-${theme}`, '390x844');
    await reference.close();
    expect(errors).toEqual([]);

    async function capture(target: Page, name: string, dimensions = '1440x900') {
      await target.evaluate(() => document.fonts.ready);
      const path = resolve(results, `${name}-${dimensions}.png`);
      await target.screenshot({ path, animations: 'disabled' });
      await testInfo.attach(name, { path, contentType: 'image/png' });
    }
  });
}

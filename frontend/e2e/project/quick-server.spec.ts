import { test, expect } from '@playwright/test';
import { api } from '../helpers/api';
import { setSettledTheme } from '../helpers/theme';

test('Studio quick server settings and restart', async ({ page }) => {
  test.setTimeout(120000);
  const [project] = await api<{ name: string }[]>('/api/watch-paths');
  const slug = project.name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
  let legacy = true;
  await page.route('**/deploy/settings', route => route.fulfill({ json: {
    deployClass: 'K3', holdAutomatic: false, betaReleaseBy: 'owner', quickChanges: 'beta-and-master',
    ...(!legacy && { quickScope: 'interface-and-server', isStudio: true }),
    canEdit: true, quickChangeGoal: 95, quickChangeHoldLine: 90,
  } }));
  await page.route('**/api/integrations/quality-studio/status**', route => route.fulfill({ json: {
    state: 'unreachable', configured: false, owner: false, repositoryId: null,
  } }));
  let restarting = false;
  await page.route('**/api/system/restart', route => route.fulfill({ json: { restarting } }));
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.text());
  });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await page.goto('/#/projects/' + slug + '/settings/deploy');
  const quick = page.getByRole('combobox', { name: 'Quick changes', exact: true });
  await expect(quick).toBeVisible();
  const scope = page.getByLabel('What may go quickly');
  await expect(scope).toHaveCount(0);
  if (process.env.JOB_RESULTS_DIR) {
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        await quick.evaluate(element => element.scrollIntoView({ block: 'center' }));
        await page.screenshot({
          path: process.env.JOB_RESULTS_DIR + '/settings/before-' + width + '-' + theme + '.png',
        });
      }
    }
  }
  legacy = false;
  await page.reload();
  await expect(scope).toHaveValue('interface-and-server');
  const notice = page.getByRole('alert').filter({ hasText: 'Studio restarts for about one minute' });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      await quick.evaluate(element => element.scrollIntoView({ block: 'center' }));
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await expect(scope).toBeInViewport();
      if (process.env.JOB_RESULTS_DIR) await page.screenshot({
        path: process.env.JOB_RESULTS_DIR + '/settings/after-' + width + '-' + theme + '.png',
      });
      restarting = true;
      await expect(notice).toBeVisible({ timeout: 10000 });
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await expect(notice).toBeInViewport({ ratio: 1 });
      await expect(scope).toBeInViewport();
      const bounds = await notice.boundingBox();
      expect(bounds!.y + bounds!.height).toBeLessThanOrEqual((await scope.boundingBox())!.y);
      expect(await notice.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      if (process.env.JOB_RESULTS_DIR) await page.screenshot({
        path: process.env.JOB_RESULTS_DIR + '/restart/after-' + width + '-' + theme + '.png',
      });
      if (width === 390 && theme === 'dark') {
        // Hold one response past the polling timeout, then let the next poll recover.
        await page.route('**/api/system/restart', async route => {
          await page.waitForRequest('**/api/system/restart');
          await route.fulfill({ json: { restarting: true } });
        }, { times: 1 });
        await page.waitForRequest('**/api/system/restart');
        await page.waitForRequest('**/api/system/restart');
        await expect(notice).toBeVisible();
      }
      restarting = false;
      await expect(notice).toBeHidden({ timeout: 10000 });
    }
  }
  expect(errors).toEqual([]);
});

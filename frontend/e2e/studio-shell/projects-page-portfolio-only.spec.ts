import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { dismissDevErrorDialog, setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5388: the Projects page shows the header (filter and board button) and
 * the project portfolio table only. The outdated "Lane counts by project" and
 * "Workspaces and destinations" blocks are gone; old `#/projects` links still
 * open the page, and a stored preference of the removed workspace tree is
 * ignored without an error.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', 'test-results'), 'projects-page');
const RETIRED_TREE_KEYS = [
  'atp.studio.explorer.metrics',
  'atp.studio.explorer.expanded',
  'atp.studio.explorerSections',
  'atp.studio.explorer.workbenches.state.v2',
];

test.use({ reducedMotion: 'reduce' });

test('Projects shows the header and the portfolio table without the removed blocks', async ({ page }) => {
  test.setTimeout(180_000);
  mkdirSync(RESULTS, { recursive: true });
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  // A browser that used the removed tree still carries its preferences.
  await page.addInitScript(keys => {
    if (sessionStorage.getItem('agt-5388-seeded')) return;
    sessionStorage.setItem('agt-5388-seeded', '1');
    localStorage.setItem(keys[0], 'dots');
    localStorage.setItem(keys[1], '["Agent Software Studio"]');
    localStorage.setItem(keys[2], '{"workspace":true');
    localStorage.setItem(keys[3], 'not json');
  }, RETIRED_TREE_KEYS);

  // An old deep link opens the page directly.
  await page.goto('/#/projects');
  await dismissDevErrorDialog(page);
  const projects = page.getByTestId('work-projects');
  await expect(projects).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('studio-nav-projects')).toHaveAttribute('aria-current', 'page');

  await expect(projects.getByTestId('work-projects-filter')).toBeVisible();
  await expect(projects.getByTestId('work-projects-open-board')).toBeVisible();
  await expect(projects.getByRole('heading', { name: /Project portfolio directory/ })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Lane counts by project' })).toHaveCount(0);
  await expect(page.getByRole('heading', { name: 'Workspaces and destinations' })).toHaveCount(0);
  await expect(page.getByTestId('studio-projects')).toHaveCount(0);
  await expect(page.getByTestId('work-project-lanes-toggle')).toHaveCount(0);

  for (const key of RETIRED_TREE_KEYS) {
    expect(await page.evaluate(name => localStorage.getItem(name), key), key).toBeNull();
  }

  for (const width of [1400, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] satisfies Theme[]) {
      await setTheme(page, theme);
      await expect(projects).toBeVisible();
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(overflow, `horizontal overflow at ${width}px ${theme}`).toBeLessThanOrEqual(0);
      await page.screenshot({ path: join(RESULTS, `projects-${width}-${theme}.png`), fullPage: true });
    }
  }
  expect(pageErrors).toEqual([]);
});

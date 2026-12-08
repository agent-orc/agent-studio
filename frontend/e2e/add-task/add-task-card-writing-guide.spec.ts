import { test, expect } from '@playwright/test';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { setTheme } from '../helpers/theme';

const evidence = process.env['JOB_RESULTS_DIR'];

/**
 * AGT-4726: the create dialog shows the project's effective card-writing
 * guide (platform default plus project addition) as collapsible help, the same
 * text that authoring runs receive through the rule blocks.
 */
test('the create dialog shows the card-writing guide of the selected project', async ({ page }) => {
  const [project] = await api<Array<{ path: string; name: string }>>('/api/watch-paths');
  const guide = await api<{ version: string; markdown: string }>(
    '/api/projects/' + encodeURIComponent(project.name) + '/card-writing-guide');
  expect(guide.markdown).toContain('#### Checklist');

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await page.getByRole('button', { name: /add task/i }).first().click();
  await page.getByTestId('create-project-select').selectOption(project.path);

  const control = page.getByTestId('create-card-guide');
  await expect(control).toHaveAttribute('aria-expanded', 'false');
  await expect(page.getByTestId('create-card-guide-body')).toHaveCount(0);
  await control.click();
  await expect(control).toHaveAttribute('aria-expanded', 'true');
  const body = page.getByTestId('create-card-guide-body');
  await expect(body).toContainText('Agent brief');
  await expect(body).toContainText('Checklist');
  await expect(page.getByTestId('create-card-guide-version')).toHaveText(`Guide version ${guide.version}`);

  await body.scrollIntoViewIfNeeded();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    if (evidence) await page.screenshot({ path: join(evidence, `card-writing-guide-help-${theme}.png`) });
  }

  await control.click();
  await expect(body).toHaveCount(0);
});

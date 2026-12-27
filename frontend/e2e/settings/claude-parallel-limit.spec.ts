import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { installRoutes } from '../helpers/ui-foundation-surfaces';

test.use({ serviceWorkers: 'block', reducedMotion: 'reduce' });

// AGT-5482: the shared Claude limit in the usage settings.
for (const width of [390, 1400]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`shows, saves and refuses the shared Claude limit at ${width} px in ${theme}`, async ({ page }, testInfo) => {
      const pageErrors: string[] = [];
      page.on('pageerror', error => pageErrors.push(error.message));
      // The shared stubs answer some unrelated reads with an error status; the browser logs those itself.
      page.on('console', message => {
        if (message.type() === 'error' && !message.text().startsWith('Failed to load resource')) pageErrors.push(message.text());
      });
      const output = process.env.JOB_RESULTS_DIR ?? testInfo.outputDir;
      mkdirSync(output, { recursive: true });
      await page.setViewportSize({ width, height: 900 });
      await installRoutes(page);
      await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
      await page.route('**/api/cli/quota/caps', route => route.fulfill({ json: { defaultCapPct: 95, caps: {} } }));
      await page.route('**/api/cli/quota/history*', route => route.fulfill({ json: { windows: [] } }));
      await page.route('**/api/cli/quota/wait-policy', route => route.fulfill({ json: { enabled: true, thresholdMinutes: 30 } }));
      await page.route('**/api/model-selection/policy/pace', route => route.fulfill({ json: [] }));
      await page.route('**/api/watcher/status', route => route.fulfill({ json: { options: { enabled: false } } }));
      const stored = { limit: 6 as number | null, activeAttempts: 4, defaultLimit: 6, minLimit: 1, maxLimit: 40, canChange: true };
      await page.route('**/api/cli/quota/claude-parallel-limit', async route => {
        if (route.request().method() === 'PUT') {
          const { limit } = route.request().postDataJSON() as { limit: number | null };
          if (limit !== null && (limit < 1 || limit > 40)) {
            await route.fulfill({ status: 400, json: {
              error: 'The shared limit must be a whole number from 1 to 40, or "No shared limit".' } });
            return;
          }
          stored.limit = limit;
        }
        await route.fulfill({ json: stored });
      });
      await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
      await page.goto('/#/workspace/settings/guardrails');

      const section = page.getByTestId('claude-parallel-limit');
      const value = section.getByTestId('claude-limit-value');
      const inForce = section.getByTestId('claude-limit-in-force');
      const save = section.getByRole('button', { name: 'Save' });
      const capture = async (state: string) => {
        await section.scrollIntoViewIfNeeded();
        await page.screenshot({ path: join(output, `claude-limit-${state}-${width}-${theme}.png`), animations: 'disabled' });
      };
      await expect(inForce).toHaveText('6');
      await expect(section.getByTestId('claude-limit-active')).toHaveText('4');
      await expect(section.getByText('The limit counts coding runs and reviews on all hosts together.')).toBeVisible();

      await value.fill('12');
      await save.click();
      await expect(inForce).toHaveText('12');
      await capture('saved');
      if (width === 390) {
        for (const control of [value, save]) expect((await control.boundingBox())!.height).toBeGreaterThanOrEqual(44);
      }

      await value.fill('41');
      await save.click();
      await expect(section.getByRole('alert')).toContainText('from 1 to 40');
      await expect(inForce).toHaveText('12');
      await expect(value).toHaveValue('41');
      await capture('refused');

      await section.getByRole('checkbox', { name: 'No shared limit' }).check();
      await save.click();
      await expect(inForce).toHaveText('No shared limit');
      await expect(value).toBeDisabled();
      await expect(section.getByRole('alert')).toHaveCount(0);
      await page.reload();
      await expect(inForce).toHaveText('No shared limit');
      await capture('unlimited');

      const box = (await section.boundingBox())!;
      expect(box.x + box.width).toBeLessThanOrEqual(width);
      expect(await section.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      expect(pageErrors).toEqual([]);
    });
  }
}

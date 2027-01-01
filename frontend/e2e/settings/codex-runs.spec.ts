import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { installRoutes } from '../helpers/ui-foundation-surfaces';

test.use({ serviceWorkers: 'block', reducedMotion: 'reduce' });

for (const width of [390, 1440]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`Codex sign-ins at ${width} px in ${theme}`, async ({ page }, testInfo) => {
      const pageErrors: string[] = [];
      page.on('pageerror', error => pageErrors.push(error.message));
      // The shared stubs answer some unrelated reads with an error status; the browser logs those itself.
      page.on('console', message => {
        if (message.type() === 'error' && !message.text().startsWith('Failed to load resource')) pageErrors.push(message.text());
      });
      const output = join(process.env.JOB_RESULTS_DIR ?? testInfo.outputDir, 'codex');
      mkdirSync(output, { recursive: true });
      await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
      await installRoutes(page);
      await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
      await page.route('**/api/cli/quota/caps', route => route.fulfill({ json: { defaultCapPct: 95, caps: {} } }));
      await page.route('**/api/cli/quota/history*', route => route.fulfill({ json: { windows: [{
        kind: 'weekly', label: 'Weekly', points: [], forecast: { currentPct: 30, ratePctPerHour: 3 },
      }] } }));
      await page.route('**/api/cli/quota/wait-policy', route => route.fulfill({ json: { enabled: true, thresholdMinutes: 30 } }));
      await page.route('**/api/model-selection/policy/pace', route => route.fulfill({ json: [] }));
      await page.route('**/api/watcher/status', route => route.fulfill({ json: { options: { enabled: false } } }));
      await page.route('**/api/cli/quota/claude-parallel-limit', route => route.fulfill({ json: {
        limit: 6, activeAttempts: 4, defaultLimit: 6, minLimit: 1, maxLimit: 40, canChange: true,
      } }));
      await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
      let missingSlots = false;
      await page.route('**/api/cli/quota/codex-runs-per-sign-in', route => {
        expect(route.request().method()).toBe('GET');
        return route.fulfill({ json: {
          limit: null, recommended: 3, minLimit: 1, maxLimit: 6, canChange: true, version: 7,
          hosts: ['Maple', 'Birch', 'Willow'].map((displayName, index) => ({
            displayName, hostname: displayName.toLowerCase(), override: null, limitInForce: 3, source: 'recommended',
            validSignIns: 1, placesInUse: 2, hostSlotsInForce: [5, 6, 3][index], runsAtMost: 3, state: 'applied',
            ...(missingSlots && index === 0 ? { hostSlotsInForce: null, runsAtMost: null } : {}),
          })),
        } });
      });
      await page.goto('/#/workspace/settings/guardrails');
      const section = page.getByTestId('claude-parallel-limit');
      await expect(section.getByTestId('claude-limit-in-force')).toHaveText('6');
      const capture = async (name: string) => {
        await page.screenshot({path: join(output, name + '-' + width + '-' + theme + '.png'), animations: 'disabled'});
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      };
      const setting = page.getByTestId('codex-runs');
      await expect(setting.getByRole('status')).toContainText('Up to 9 cards');
      await section.evaluate(el => el.scrollIntoView({block: 'start'}));
      await capture('after');
      await setting.getByRole('button', { name: 'Custom' }).click();
      await setting.getByRole('button', { name: '6', exact: true }).click();
      await expect(setting.getByRole('status')).toContainText('Up to 14 cards');
      await setting.evaluate(el => el.scrollIntoView({block: 'center'}));
      expect(await setting.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
      await capture('custom');

      const press = async (key: string) => page.keyboard.press(key);
      const help = setting.getByRole('button', { name: 'What is this?' });
      await page.emulateMedia({ reducedMotion: 'reduce' });
      await help.focus();
      await press('Enter');
      const popover = page.getByTestId('concept-help-popover-codex-runs');
      await expect(popover).toBeVisible();
      await capture('help');
      await press('Escape');
      await expect(popover).toHaveCount(0);
      await press('Enter');
      await expect(popover.getByRole('button', { name: 'Show how it works' })).toBeFocused();
      await press('Enter');
      const dialog = page.getByRole('dialog', { name: 'Codex runs per sign-in' });
      await expect(dialog).toBeVisible();
      const next = dialog.getByRole('button', { name: 'Next step' });
      await expect(dialog.getByText('Step 1 of 7')).toBeVisible();
      expect(await page.evaluate(() => matchMedia('(prefers-reduced-motion: reduce)').matches)).toBe(true);
      await expect(dialog.getByRole('button', { name: 'Play' })).toHaveCount(0);
      const tabTo = async (target: import('@playwright/test').Locator) => {
        for (let count = 0; count < 10; count++) {
          if (await target.evaluate(el => el === document.activeElement)) return;
          await press('Tab');
        }
        await expect(target).toBeFocused();
      };
      await tabTo(next);
      for (let step = 2; step <= 7; step++) {
        await press('Enter');
        await expect(dialog.getByText('Step ' + step + ' of 7')).toBeVisible();
        if (step >= 4) await capture('step-' + step);
      }
      await tabTo(dialog.getByRole('link', {name: 'Read more'}));
      await press('Enter');
      const guide = page.locator('app-codex-guide');
      await expect(guide.getByRole('heading', { name: 'Three limits' })).toBeVisible();
      await expect(page).toHaveURL(/#\/workspace\/settings\/codex-runs$/);
      if (width === 1440 && theme === 'light') {
        await page.reload();
        await expect(guide).toBeVisible();
      }
      await expect(guide.getByText('Cards at the same time')).toContainText('9');
      await guide.getByRole('button', { name: '6', exact: true }).focus();
      await press('Enter');
      await expect(guide.getByText('Cards at the same time')).toContainText('14');
      await expect(guide.getByText('7%')).toBeVisible();
      await expect(guide.getByText('10 h')).toBeVisible();
      await guide.getByRole('button', {name: 'Remove a slot on Maple'}).focus();
      await press('Enter');
      await expect(guide.getByText('Cards at the same time')).toContainText('13');
      await press('Tab');
      await press('Enter');
      await expect(guide.getByText('Cards at the same time')).toContainText('14');
      await guide.evaluate(el => el.scrollIntoView({block: 'start'}));
      expect(await guide.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
      // Fit the complete article inside the settings panel for a single capture.
      const bounds = await guide.boundingBox();
      await page.setViewportSize({ width, height: Math.ceil(bounds!.height) + 360 });
      await guide.evaluate(el => el.scrollIntoView({block: 'start'}));
      await guide.screenshot({path: join(output,'guide-'+width+'-'+theme+'.png'), animations: 'disabled'});
      await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
      missingSlots = true;
      const coding = { hostId: 'Maple', name: 'Maple', capabilities: [{ key: 'executor:coding' }] };
      await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({ json: [
        { ...coding, runnerId: 'old', lastSeenAt: '2026-12-31T11:00:00Z', effectiveMaxParallelism: 5 },
        { ...coding, runnerId: 'new', lastSeenAt: '2026-12-31T12:00:00Z' },
      ] }));
      await guide.getByRole('link', {name: 'Back to the setting'}).first().focus();
      await press('Enter');
      await expect(setting).toBeFocused();
      await expect(setting.getByRole('status')).toContainText('Up to 6 cards');
      await expect(setting.getByRole('status')).toContainText('Missing data for 1 host');
      const snapshot = async (view: string, target: typeof setting) => {
        await target.evaluate(el => el.scrollIntoView({block: 'center'}));
        await capture(view + '-after');
      };
      await expect(help).toHaveCSS('border-radius', '4px');
      await snapshot('setting', help);
      await page.goto('/#/workspace/settings/codex-runs');
      await expect(guide.getByText('Host slots · Unknown')).toBeVisible();
      await expect(guide.getByText('Cards at the same time')).toContainText('Missing data for 1 host');
      await expect(guide.getByText('Not enough readings yet')).toHaveCount(2);
      await expect(guide.getByText('Host slots missing')).toBeVisible();
      await snapshot('simulator', guide.getByText('Host slots · Unknown'));
      expect(pageErrors).toEqual([]);
    });
  }
}

test('renders the isolated server response and uses the wire recommendation', async ({ page }) => {
  test.skip(!process.env.PW_E2E_BACKEND_PORT, 'Requires the isolated Studio test server.');
  const url = '/api/cli/quota/codex-runs-per-sign-in';
  const reply = await page.request.get(url, { headers: { 'X-Client-Id': 'local-default' } });
  expect(reply.ok()).toBe(true);
  const body = await reply.text();
  const settings = JSON.parse(body);
  expect(settings).toMatchObject({
    limit: null, recommended: 3, minLimit: 1, maxLimit: 6, canChange: expect.any(Boolean),
    version: expect.any(Number), hosts: expect.any(Array),
  });
  await installRoutes(page);
  await page.route('**' + url, route => route.fulfill({ contentType: 'application/json', body }));
  await page.goto('/#/workspace/settings/guardrails');
  const section = page.getByTestId('codex-runs');
  await expect(section.getByRole('button', { name: 'Recommended (3)' })).toHaveAttribute('aria-pressed', 'true');
  await expect(section.getByRole('button', { name: 'Save' })).toBeDisabled();
});

import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { expect, test } from '../fixtures/dev-backend';
import { setTheme } from '../helpers/theme';
import type { SkillLibraryDetail, SkillLibraryEntry } from '../../src/app/features/team-member-team/skill-library/skill-library.model';

/**
 * AGT-5076: the Skill library lists the skill packages the isolated backend delivers
 * (read from the embedded sidecars through the validator) and opens one skill's detail.
 * A fresh workspace has no recorded runs, so the real detail reads "Not used yet"; a
 * second pass adds package errors to the real list and two cards to the real detail
 * to capture the error row and the used state.
 */
const resultsDir = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'skill-library');

async function capture(page: Page, library: Locator, name: string): Promise<void> {
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.mouse.move(0, 0);
      expect(await library.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      const detail = library.getByTestId('skill-detail');
      if (width === 390) await detail.evaluate(element => element.scrollIntoView({ block: 'start' }));
      else await library.evaluate(element => element.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: join(resultsDir, `skill-library-${name}-${width}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}

test('the Skill library lists the installed skills and opens one with its usage', async ({ page, devBackend }) => {
  test.setTimeout(120_000);
  mkdirSync(resultsDir, { recursive: true });
  const errors: string[] = [];
  page.on('pageerror', failure => errors.push(failure.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });

  const response = await fetch(`${devBackend.baseUrl}/api/workspaces`, { headers: { 'X-Client-Id': 'local-default' } });
  expect(response.ok).toBe(true);
  const [workspace] = await response.json() as { id: string }[];
  expect(workspace).toBeDefined();

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/workspace/team?workspace=${encodeURIComponent(workspace.id)}`, { waitUntil: 'domcontentloaded' });
  await page.getByRole('button', { name: 'Skill library', exact: true }).click();
  await expect(page).toHaveURL(/#\/workspace\/team\/skills/);

  const library = page.getByTestId('skill-library');
  await expect(library.getByRole('heading', { name: 'Skill library', exact: true })).toBeVisible();
  const angular = library.getByTestId('skill-row-studio/angular');
  const dotnet = library.getByTestId('skill-row-studio/dotnet');
  await expect(angular).toContainText('v1.0.0');
  await expect(angular).toContainText('Area best practice');
  await expect(angular).toContainText('developer');
  await expect(dotnet).toContainText('quality-lead');
  await expect(library.getByTestId('skill-row-studio/design')).toBeVisible();
  await expect(library.getByTestId('skill-row-design/editorial')).toBeVisible();
  await expect(library.getByTestId('skill-row-design/playful')).toBeVisible();

  // Arrow keys move selection and focus, Enter moves focus to the detail.
  const detail = library.getByTestId('skill-detail');
  await angular.getByRole('button').focus();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowDown');
  await expect(dotnet.getByRole('button')).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(detail.getByRole('heading', { name: 'studio/dotnet', exact: true })).toBeFocused();
  await expect(detail.getByText('backend/**', { exact: true })).toBeVisible();
  await expect(detail.getByTestId('skill-unused')).toHaveText(/Not used yet/);
  await capture(page, library, 'unused');

  // The used state: the real list with package errors added, and the real detail with two cards added.
  await page.route(url => url.pathname.endsWith(`/workspaces/${workspace.id}/skills`), async route => {
    const real = await route.fetch();
    const body = await real.json() as SkillLibraryEntry[];
    body.push({ package: 'studio-broken', id: null, kind: null, version: null, ownerRoleId: null, roles: [], paths: [], modes: [],
      error: 'schemaVersion must be 1.' });
    body.push({ package: 'studio-duplicate', id: null, kind: null, version: null, ownerRoleId: null, roles: [], paths: [], modes: [],
      error: 'duplicate-skill-id' });
    await route.fulfill({ response: real, json: body });
  });
  await page.route(url => url.pathname.endsWith('/skills/studio/angular'), async route => {
    const real = await route.fetch();
    const body = await real.json() as SkillLibraryDetail;
    body.usage = [
      { projectId: 'demo-app', projectName: 'Demo App', cardKey: 'DEMO-42', title: 'Skill library list and detail panel',
        state: 'Review', lastUsedUtc: '2026-12-18T15:20:00Z', runs: 2, versions: ['1.0.0'] },
      { projectId: 'demo-app', projectName: 'Demo App', cardKey: 'DEMO-37', title: 'Team catalog comparison view',
        state: 'Completed', lastUsedUtc: '2026-12-15T09:05:00Z', runs: 1, versions: ['1.0.0'] },
    ];
    await route.fulfill({ response: real, json: body });
  });
  await page.reload({ waitUntil: 'domcontentloaded' });
  const broken = library.getByTestId('skill-row-studio-broken');
  await expect(broken).toContainText('Package error');
  await expect(broken).toContainText('schemaVersion must be 1.');
  await expect(library.getByRole('heading', { name: /7 skill packages · 2 with errors/ })).toBeVisible();
  await angular.getByRole('button').click();
  await expect(detail.getByRole('heading', { name: 'studio/angular', exact: true })).toBeVisible();
  const usage = detail.getByTestId('skill-usage');
  await expect(usage.getByRole('listitem')).toHaveCount(2);
  await expect(usage.getByRole('listitem').first()).toContainText('DEMO-42');
  await capture(page, library, 'used');

  const duplicate = library.getByTestId('skill-row-studio-duplicate');
  await expect(duplicate).toContainText('duplicate-skill-id');
  await duplicate.getByRole('button').click();
  await expect(detail.getByRole('heading', { name: 'studio-duplicate', exact: true })).toBeVisible();
  await expect(detail).toContainText('duplicate-skill-id');
  await expect(detail).toContainText('cannot be selected by a run until its error is resolved');
  await capture(page, library, 'duplicate');

  expect(errors).toEqual([]);
});

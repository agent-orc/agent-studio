import { test, expect } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api } from '../helpers/api';
import { setTheme } from '../helpers/theme';

/**
 * Verifies the per-project Settings rail renders the real
 * <app-project-settings-panel> (not the shell placeholder) when
 * deep-linked, mirrors the global Workspace-settings home, and surfaces
 * the inherited global defaults read-only with working deep-links into
 * the matching global Workspace-settings sections.
 *
 * The default-agent card now labels the workspace value as a fallback because
 * Project Basics owns the editable per-project override. Usage caps remain
 * inherited and read-only. We assert both scope badges and that the "Open
 * Workspace settings" / "Manage usage caps" links open the global settings page on
 * the right section. AGT-1812 adds a third,
 * editable "Orchestrator" card (workspace-default model + autonomy); we
 * assert it renders with interactive controls. The embedded project-detail
 * overrides (workspace dropdown) must still render below. Every branch only
 * reads (no edit is submitted), so the spec is non-billable and idempotent.
 */

interface WatchPath { name: string; path: string }

const SCREENSHOT_DIR = (() => {
  const fromEnv = process.env.PROJECT_SHELL_RESULTS_DIR;
  if (fromEnv && fromEnv.trim()) return fromEnv;
  return path.resolve(__dirname, '..', '..', 'playwright-screenshots', 'project-settings-panel');
})();

let projectName = '';

function slugFor(name: string): string {
  return name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
}

test.beforeAll(async () => {
  fs.mkdirSync(SCREENSHOT_DIR, { recursive: true });
  const paths = await api<WatchPath[]>('/api/watch-paths');
  expect(paths.length).toBeGreaterThanOrEqual(1);
  const preferred = paths.find(p => /agent.?task|software.?studio/i.test(p.name)) ?? paths[0];
  projectName = preferred.name;
});

test('settings rail renders the real panel mirroring the global defaults', async ({ page }) => {
  const slug = slugFor(projectName);
  await page.goto(`/#/projects/${slug}/settings`);

  await expect(page.getByTestId('project-shell')).toBeVisible({ timeout: 10_000 });
  // The shell mounts the real panel as the settings rail content.
  await expect(page.getByTestId('project-shell-panel-settings')).toBeVisible();
  const panel = page.getByTestId('project-settings-panel');
  await expect(panel).toBeVisible();

  // Header mirrors the global home: title + "this project" scope chip.
  await expect(panel.getByTestId('project-settings-title')).toHaveText('Settings');
  await expect(panel.getByTestId('project-settings-desc')).toBeVisible();

  // Default-agent card: workspace fallback beneath the editable Project Basics override.
  const agentCard = panel.getByTestId('project-settings-default-agent');
  await expect(agentCard).toBeVisible();
  await expect(panel.getByTestId('project-settings-default-agent-inherited')).toHaveText('Workspace fallback');
  await expect(panel.getByTestId('project-settings-default-agent-chip')).toBeVisible();
  await expect(panel.getByTestId('project-settings-open-workspace')).toBeVisible();

  // Usage-caps card: inherited, read-only summary + deep-link.
  const capsCard = panel.getByTestId('project-settings-usage-caps');
  await expect(capsCard).toBeVisible();
  await expect(panel.getByTestId('project-settings-usage-caps-inherited')).toHaveText('Inherited');
  await expect(panel.getByTestId('project-settings-open-caps')).toBeVisible();

  // Project overrides still render below (embedded project-detail).
  await expect(page.getByTestId('project-detail-workspace')).toBeVisible();

  await page.screenshot({ path: path.join(SCREENSHOT_DIR, '01-settings-panel.png'), fullPage: true });
});

test('workspace-default Orchestrator card is editable in the Workspace defaults section', async ({ page }) => {
  // AGT-1812: the third Workspace-defaults card is the new editable
  // orchestrator tier (model + autonomy) that writes the owning workspace's
  // defaults. A project override still wins and lives in the section below.
  const slug = slugFor(projectName);
  await page.goto(`/#/projects/${slug}/settings`);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible({ timeout: 10_000 });

  const orchCard = page.getByTestId('project-settings-orchestrator');
  await expect(orchCard).toBeVisible();
  // Unlike the read-only fallback/inherited cards, this one is an editable workspace default.
  await expect(page.getByTestId('project-settings-orchestrator-editable')).toHaveText('Workspace default');
  // Both controls render and are interactive (no run in flight -> not disabled).
  const modelSelect = page.getByTestId('project-settings-orchestrator-model');
  const autonomySelect = page.getByTestId('project-settings-orchestrator-autonomy');
  await expect(modelSelect).toBeVisible();
  await expect(autonomySelect).toBeVisible();
  await expect(modelSelect).toBeEnabled();
  await expect(autonomySelect).toBeEnabled();
  // The autonomy select offers the platform-default sentinel plus 0..4 stops.
  await expect(autonomySelect.locator('option')).toHaveCount(6);

  await orchCard.screenshot({ path: path.join(SCREENSHOT_DIR, '04-orchestrator-card--real.png') });
});

test('default-agent link opens the global Workspace-settings home', async ({ page }) => {
  const slug = slugFor(projectName);
  await page.goto(`/#/projects/${slug}/settings`);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible({ timeout: 10_000 });

  await page.getByTestId('project-settings-open-workspace').click();

  await expect(page.getByTestId('workspace-settings-inline')).toBeVisible();
  await expect(page.getByTestId('workspace-settings-models-panel')).toBeVisible();

  await page.screenshot({ path: path.join(SCREENSHOT_DIR, '02-workspace-home.png'), fullPage: true });
});

test('usage-caps link opens the global usage-caps section', async ({ page }) => {
  const slug = slugFor(projectName);
  await page.goto(`/#/projects/${slug}/settings`);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible({ timeout: 10_000 });

  await page.getByTestId('project-settings-open-caps').click();

  await expect(page.getByTestId('workspace-settings-inline')).toBeVisible();
  await expect(page.getByTestId('cli-admin-panel')).toBeVisible();

  await page.screenshot({ path: path.join(SCREENSHOT_DIR, '03-usage-caps.png'), fullPage: true });
});

test('owner can configure and test a production incident webhook', async ({ page }) => {
  let destination = '';
  let tests = 0;
  await page.route(/\/api\/projects\/[^/]+\/incident-webhook(?:\/test)?$/, async route => {
    const request = route.request();
    if (request.url().endsWith('/test')) {
      tests++;
      await route.fulfill({ json: { delivered: true } });
      return;
    }
    if (request.method() === 'PUT') {
      const body = request.postDataJSON() as { url: string | null };
      destination = body.url ? 'hooks.example' : '';
    }
    await route.fulfill({ json: { configured: !!destination, destination } });
  });
  await page.goto(`/#/projects/${slugFor(projectName)}/settings`);
  const settings = page.getByTestId('incident-webhook-settings');
  await expect(settings).toBeVisible();
  await settings.getByTestId('incident-webhook-url').fill('https://hooks.example/incident?token=secret');
  await settings.getByTestId('incident-webhook-save').click();
  await expect(settings).toContainText('Sending to hooks.example');
  await expect(settings).not.toContainText('token=secret');
  await settings.getByTestId('incident-webhook-test').click();
  await expect(settings).toContainText('Test message delivered.');
  expect(tests).toBe(1);
  await settings.screenshot({ path: path.join(SCREENSHOT_DIR, '05-incident-webhook.png') });
});


test('Owner changes the deploy class and automatic hold', async ({ page }) => {
  let settings = { deployClass: 'K2', holdAutomatic: false };
  await page.route(/\/api\/projects\/[^/]+\/deploy\/settings$/, async route => {
    if (route.request().method() === 'PUT') {
      settings = route.request().postDataJSON() as typeof settings;
      return route.fulfill({ json: settings });
    }
    await route.fulfill({ json: { ...settings, canEdit: true } });
  });
  await page.goto(`/#/projects/${slugFor(projectName)}/settings`);
  const section = page.getByTestId('deploy-class-settings');
  await expect(section.getByLabel('Deploy class')).toHaveValue('K2');
  await section.getByLabel('Deploy class').selectOption('K1');
  await section.getByLabel('Hold automatic K1 deployment').check();
  await section.getByRole('button', { name: 'Save deploy settings' }).click();
  await expect(section.getByRole('status')).toHaveText('Deploy settings saved.');
  expect(settings).toEqual({ deployClass: 'K1', holdAutomatic: true });
  const dir = process.env.JOB_RESULTS_DIR ?? SCREENSHOT_DIR;
  fs.mkdirSync(dir, { recursive: true });
  for (const [width, height] of [[1280, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await section.screenshot({ path: path.join(dir, `deploy-class-settings-${width}-${theme}.png`) });
    }
  }
});

test('Owner changes the automatic acceptance setting and daily cap', async ({ page }) => {
  const pageErrors: string[] = [];
  const consoleErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') consoleErrors.push(`${message.location().url} ${message.text()}`);
  });
  // The isolated fixture has no Quality Studio binding. Render the normal
  // unavailable state without an unrelated missing-binding HTTP error.
  await page.route('**/api/integrations/quality-studio/status**', route => route.fulfill({ json: {
    state: 'unreachable', configured: false, owner: false, repositoryId: null,
  } }));
  let settings = { enabled: false, dailyCap: 10, canEdit: true };
  let releaseSave: () => void = () => {};
  const waitForSave = new Promise<void>(resolve => { releaseSave = resolve; });
  await page.route(/\/api\/projects\/[^/]+\/acceptance-rail$/, async route => {
    if (route.request().method() === 'PUT') {
      await waitForSave;
      settings = { ...route.request().postDataJSON(), canEdit: true };
    }
    await route.fulfill({ json: settings });
  });
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto(`/#/projects/${slugFor(projectName)}/settings`);
  const section = page.getByTestId('acceptance-rail-settings');
  const save = section.getByTestId('acceptance-rail-save');
  await expect(section.getByRole('switch')).not.toBeChecked();
  await expect(section.getByLabel('Daily cap (UTC)')).toHaveValue('10');
  await section.getByRole('switch').check();
  await section.getByLabel('Daily cap (UTC)').fill('5');
  const dir = process.env.JOB_RESULTS_DIR ?? SCREENSHOT_DIR;
  fs.mkdirSync(dir, { recursive: true });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setTheme(page, 'light');
  await save.click();
  try {
    await expect(save).toHaveAttribute('aria-busy', 'true');
    await expect(save).toBeDisabled();
    await expect(section.getByRole('switch')).toBeDisabled();
    expect(await save.evaluate(element => getComputedStyle(element, '::before').animationDuration)).toBe('0s');
    await section.screenshot({ path: path.join(dir, 'acceptance-rail-settings-pending.png'), animations: 'disabled' });
  } finally {
    releaseSave();
  }
  await expect(section.getByRole('status')).toHaveText('Acceptance rail settings saved.');
  await expect(save).toBeEnabled();
  expect(settings).toEqual({ enabled: true, dailyCap: 5, canEdit: true });
  for (const [width, height] of [[1280, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      const box = await section.boundingBox();
      expect(box!.x + box!.width).toBeLessThanOrEqual(width + 1);
      await section.screenshot({ path: path.join(dir, `acceptance-rail-settings-${width}-${theme}.png`), animations: 'disabled' });
    }
  }
  settings = { ...settings, canEdit: false };
  const loaded = page.waitForResponse(response => response.url().endsWith('/acceptance-rail')
    && response.request().method() === 'GET');
  await page.reload();
  await loaded;
  await expect(section).toHaveCount(0);
  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

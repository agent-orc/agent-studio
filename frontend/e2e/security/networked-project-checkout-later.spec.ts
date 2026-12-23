import { totp } from '../helpers/totp';
import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { basename, join } from 'node:path';
import { test, expect } from '@playwright/test';
import { setTheme } from '../helpers/theme';

const results = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'networked-project-checkout');
const originUrl = 'https://github.com/agent-studio/first-run-e2e.git';
test('a later repository URL offers checkout progress, failure, retry and success', async ({ page }) => {
  test.setTimeout(180_000);
  page.setDefaultTimeout(30_000);
  const workspace = process.env.PW_E2E_WORKSPACE!;
  mkdirSync(results, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  const gate = page.getByTestId('auth-gate');
  await gate.getByLabel('Username').fill('checkout-owner');
  await gate.getByLabel('Display name').fill('Checkout Owner');
  await gate.getByLabel('Installer owner code').fill(`${basename(workspace!)}-owner-code`);
  await gate.getByLabel('Password').fill('networked checkout proof passphrase');
  await gate.getByRole('button', { name: 'Create owner' }).click();
  await gate.getByRole('button', { name: 'Set up authenticator' }).click();
  const secret = (await gate.getByTestId('totp-secret').textContent())!.trim();
  await gate.getByLabel('Authenticator code').fill(totp(secret));
  await gate.getByRole('button', { name: 'Verify authenticator' }).click();
  await gate.getByRole('button', { name: 'I stored the codes' }).click();
  await expect(gate).toHaveCount(0);
  // A project registered before its URL is known uses the same server checkout action.
  const csrf = (await page.context().cookies()).find(cookie => cookie.name === '__Host-agentstudio-csrf')!;
  const created = await page.request.post('/api/projects', {
    headers: { 'Sec-Fetch-Site': 'same-origin', 'X-CSRF-Token': decodeURIComponent(csrf.value) },
    data: { workspaceId: 'ws-default', displayName: 'Later checkout proof', shortCode: 'LCP' },
  });
  expect(created.ok(), await created.text()).toBe(true);
  const later = await created.json() as { id: string };
  await page.goto('/#/projects/later-checkout-proof/settings/repository');
  await page.reload();
  const consoleErrors: { message: string; url: string }[] = [];
  const pageErrors: string[] = [];
  const failedResponses: { status: number; path: string }[] = [];
  page.on('console', message => {
    if (message.type() === 'error') consoleErrors.push({ message: message.text(), url: message.location().url });
  });
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('response', response => {
    if (response.status() >= 400) failedResponses.push({ status: response.status(), path: new URL(response.url()).pathname });
  });
  const laterBasics = page.getByTestId('project-basics-card');
  const laterNotice = laterBasics.getByTestId('server-checkout-notice');
  await expect(laterBasics.getByTestId('project-basics-repository-url')).toHaveValue('');
  await laterBasics.getByTestId('project-basics-repository-url').fill(originUrl);
  await laterBasics.getByTestId('project-basics-save').click();
  await expect(laterNotice).toHaveAttribute('data-state', 'missing');
  const target = join(workspace, 'repository-checkouts', later.id);
  mkdirSync(target, { recursive: true });
  writeFileSync(join(target, 'keep.txt'), 'keep');

  const measurements: { state: string; width: number; theme: string; noticeWidth: number; buttonHeight: number | null; documentOverflow: number }[] = [];
  async function captureState(name: string) {
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await laterNotice.scrollIntoViewIfNeeded();
        await expect(laterNotice).toBeInViewport();
        const noticeBox = (await laterNotice.boundingBox())!;
        const button = laterNotice.getByTestId('server-checkout-create');
        const buttonBox = await button.count() ? await button.boundingBox() : null;
        const documentOverflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
        measurements.push({ state: name, width, theme, noticeWidth: noticeBox.width, buttonHeight: buttonBox?.height ?? null, documentOverflow });
        expect(noticeBox.x).toBeGreaterThanOrEqual(0);
        expect(noticeBox.x + noticeBox.width).toBeLessThanOrEqual(width + 1);
        expect(documentOverflow).toBeLessThanOrEqual(1);
        if (width === 390 && buttonBox) expect(buttonBox.height).toBeGreaterThanOrEqual(44);
        await page.screenshot({ path: join(results, `later-${name}-${width}-${theme}.png`) });
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
  }

  await captureState('missing');
  await laterNotice.getByRole('button', { name: 'Create server checkout' }).click();
  await expect(laterNotice).toHaveAttribute('data-state', 'failed');
  await expect(laterNotice).toContainText('already exists');
  expect(readFileSync(join(target, 'keep.txt'), 'utf8')).toBe('keep');
  await captureState('failed');
  rmSync(target, { recursive: true });

  // Hold polling responses while taking screenshots of the live progress state.
  let releasePoll!: () => void;
  const pollGate = new Promise<void>(resolve => { releasePoll = resolve; });
  await page.route('**/server-checkout', async route => {
    if (route.request().method() === 'GET') await pollGate;
    await route.continue();
  });
  try {
    await laterNotice.getByRole('button', { name: 'Try again' }).click();
    await expect(laterNotice).toHaveAttribute('data-state', 'running');
    await expect(laterNotice.getByTestId('server-checkout-create')).toBeDisabled();
    await captureState('running');
  } finally { releasePoll(); }
  await expect(laterNotice).toHaveAttribute('data-state', 'ready', { timeout: 120_000 });
  await expect(laterBasics.getByTestId('project-basics-repository-path')).toHaveValue(target);
  expect(existsSync(join(target, '.git'))).toBe(true);
  await captureState('ready');
  writeFileSync(join(results, 'capture-checks.json'), JSON.stringify({ measurements, consoleErrors, pageErrors, failedResponses }, null, 2));
  expect(pageErrors).toEqual([]);
});


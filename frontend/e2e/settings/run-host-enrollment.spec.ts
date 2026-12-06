import { spawn } from 'node:child_process';
import { createHmac } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { basename, join, resolve } from 'node:path';
import { test, expect, request as playwrightRequest, type Locator, type Page } from '@playwright/test';
import { setTheme } from '../helpers/theme';

/** Real HTTPS, a host process, the Owner's decision in Studio, and the first authenticated deploy claim. */
const resultDir = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'run-host-enrollment');

test.describe.configure({ mode: 'serial', retries: 0 });

function base32(secret: string): Buffer {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const char of secret.replace(/=+$/, '').toUpperCase()) bits += alphabet.indexOf(char).toString(2).padStart(5, '0');
  const bytes: number[] = [];
  for (let index = 0; index + 8 <= bits.length; index += 8) bytes.push(parseInt(bits.slice(index, index + 8), 2));
  return Buffer.from(bytes);
}

function totp(secret: string, at = Date.now()): string {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 30_000)));
  const digest = createHmac('sha1', base32(secret)).update(counter).digest();
  const offset = digest[digest.length - 1] & 0x0f;
  return String((digest.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).padStart(6, '0');
}

async function capture(page: Page, surface: Locator, name: string): Promise<void> {
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(surface).toBeVisible();
      expect(await surface.evaluate(node => node.scrollWidth - node.clientWidth)).toBeLessThanOrEqual(1);
      await surface.screenshot({ path: join(resultDir, `${name}-${width}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}

test('a run host enrolled from the Hosts wizard is online after its first claim', async ({ page }) => {
  test.setTimeout(360_000);
  page.setDefaultTimeout(45_000);
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  const workspace = process.env.PW_E2E_WORKSPACE!;
  expect(workspace).toBeTruthy();
  mkdirSync(resultDir, { recursive: true });
  await page.setViewportSize({ width: 1280, height: 900 });

  // Owner with a second factor, through the browser's own cookie jar.
  const password = ['deploy', 'owner', 'pass', 'phrase', 'long'].join('-');
  const bootstrap = await page.request.post('/api/auth/bootstrap', { timeout: 60_000, headers: { 'Sec-Fetch-Site': 'same-origin' },
    data: { username: 'run-host-owner', displayName: 'Owner', password, bootstrapCode: `${basename(workspace)}-owner-code` } });
  expect(bootstrap.ok(), `${bootstrap.status()}: ${await bootstrap.text()}`).toBeTruthy();
  const ownerHeaders = { 'X-CSRF-Token': (await bootstrap.json()).csrfToken as string, 'Sec-Fetch-Site': 'same-origin' };
  const factor = await page.request.post('/api/auth/totp/start', { headers: ownerHeaders, timeout: 60_000 });
  expect(factor.ok(), await factor.text()).toBeTruthy();
  const confirmed = await page.request.post('/api/auth/totp/confirm', { headers: ownerHeaders, timeout: 60_000,
    data: { code: totp((await factor.json()).secret) } });
  expect(confirmed.ok(), await confirmed.text()).toBeTruthy();
  const { recoveryCodes } = await confirmed.json() as { recoveryCodes: string[] };

  // Hosts > Add host > Run host (deploy), bound to one project.
  await page.goto('/#/workspace/settings/remote-hosts');
  await page.getByTestId('remote-hosts-add').click();
  const wizard = page.getByTestId('add-host-wizard');
  await wizard.getByTestId('add-host-kind-deploy').click();
  const enrollment = wizard.getByTestId('run-host-enrollment');
  await expect(enrollment).toBeVisible();
  await enrollment.getByTestId('run-host-name').fill('run-host-1');
  const project = enrollment.getByTestId('run-host-projects').getByRole('checkbox').first();
  await project.check();
  const boundProject = (await project.getAttribute('data-testid'))!.replace(/^run-host-project-/, '');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await wizard.screenshot({ path: join(resultDir, `wizard-run-host-1280-${theme}.png`) });
  }
  await enrollment.getByTestId('run-host-create').click();
  const command = enrollment.getByTestId('run-host-command');
  await expect(command).toContainText(`agent-host --request-enrollment '${new URL(page.url()).origin}'`);
  await expect(command).toContainText(`--name 'run-host-1' --purpose deploy --project '${boundProject}'`);
  await expect(command).toContainText('"$RUNNER_ID"');
  await expect(command).toContainText('agent-runner-deploy.service');
  await capture(page, command, 'wizard-command');
  const [enrollmentCommand] = (await command.textContent() ?? '').split(' &&');
  await enrollment.getByTestId('run-host-done').click();
  await expect(wizard).toHaveCount(0);

  const dll = join(resolve(__dirname, '../../..'), 'runner/bin/e2e-publish/agent-host.dll');
  const config = join(workspace, 'deploy-enrollment');
  const argumentsFromCommand = enrollmentCommand.match(/--request-enrollment '(.*?)' --name '(.*?)' --purpose deploy --project '(.*?)'/);
  expect(argumentsFromCommand).not.toBeNull();
  const [, studioUrl, name, projectId] = argumentsFromCommand!;
  const child = spawn('dotnet', [dll, '--request-enrollment', studioUrl, '--name', name, '--purpose', 'deploy', '--project', projectId], {
    env: { ...process.env, RUNNER_ENROLLMENT_CONFIG_DIR: config, SSL_CERT_FILE: join(workspace, 'localhost.crt') },
  });
  let stdout = '';
  let stderr = '';
  child.stdout.on('data', chunk => { stdout += String(chunk); });
  child.stderr.on('data', chunk => { stderr += String(chunk); });
  const finished = new Promise<number | null>(resolve => {
    child.once('error', error => { stderr += error.message; resolve(null); });
    child.once('close', resolve);
  });
  const host = await playwrightRequest.newContext({ baseURL: process.env.PW_BASE_URL, ignoreHTTPSErrors: true });
  try {
    await expect.poll(() => stdout, { message: 'The host prints a code before Owner approval', timeout: 45_000 }).toContain('Host enrollment request code:');
    const code = stdout.match(/request code: ([0-9A-F-]+)/)![1];
    expect(existsSync(join(config, 'runner.token'))).toBe(false);
    const trigger = page.getByTestId('studio-attention-trigger');
    await trigger.click();
    const queueRow = page.getByTestId('decision-queue-row').filter({ hasText: 'run-host-1' });
    await expect(queueRow).toBeVisible({ timeout: 45_000 });
    await queueRow.click();
    const attention = page.getByTestId('decision-enrollment-request');
    await expect(attention).toContainText(code);
    await expect(page.getByTestId('decision-question')).toHaveText('run-host-1');
    await expect(attention).toContainText('Deploy');
    await expect(attention).toContainText(boundProject);
    await expect(attention).toContainText('Expires');
    await capture(page, page.getByRole('article', { name: 'run-host-1' }), 'attention');
    await attention.getByRole('button', { name: 'Review enrollment' }).click();

    const pending = page.getByTestId('access-runner-request').filter({ hasText: code });
    await expect(pending).toBeFocused();
    await expect(pending).toContainText('runner.deploy');
    await expect(pending.getByRole('checkbox')).toBeChecked();
    await capture(page, pending, 'access');
    await pending.getByRole('button', { name: 'Approve', exact: true }).click();
    await expect(pending.getByTestId('host-enrollment-step-up')).toBeVisible();
    await capture(page, pending, 'access-approval');
    await pending.getByTestId('host-enrollment-step-up').fill(recoveryCodes[0]);
    await pending.getByRole('button', { name: 'Verify and approve' }).click();
    await expect(pending).toHaveCount(0);
    await expect(page.getByRole('status').filter({ hasText: 'Approved run-host-1' })).toBeVisible();
    expect(await finished, stderr).toBe(0);
    expect(stderr).toBe('');
    const runnerId = readFileSync(join(config, 'installation.env'), 'utf8').match(/^RUNNER_ID=(.+)$/m)![1];
    const secret = readFileSync(join(config, 'runner.token'), 'utf8').trim();
    expect(stdout.includes(secret)).toBe(false);
    const claim = await host.post('/api/deploy/jobs/claim', { timeout: 60_000,
      headers: { Authorization: `Bearer ${secret}` }, data: { hostId: runnerId } });
    expect(claim.ok(), `${claim.status()}: ${await claim.text()}`).toBeTruthy();

    // Hosts lists the run host online, with its last claim time and no "Not enrolled" tag.
    await page.goto('/#/workspace/settings/remote-hosts');
    const role = page.getByTestId('remote-host-role-row').filter({ hasText: 'run-host-1' });
    await expect(role).toBeVisible({ timeout: 30_000 });
    await expect(role.getByTestId('remote-host-role-label')).toContainText('Run host');
    await expect(role).toHaveAttribute('data-status', 'online');
    const machine = page.getByTestId('remote-host-primary-row').filter({ hasText: 'run-host-1' });
    await expect(machine.getByTestId('remote-host-not-enrolled')).toHaveCount(0);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.getByTestId('remote-hosts-table').screenshot({ path: join(resultDir, `hosts-run-host-online-1280-${theme}.png`) });
    }

    const listed = await page.request.get('/api/deploy/run-hosts', { timeout: 60_000 });
    expect(listed.ok(), await listed.text()).toBeTruthy();
    expect(await listed.json()).toEqual([expect.objectContaining({
      id: runnerId, name: 'run-host-1', state: 'reachable', projects: [boundProject],
    })]);
    expect(pageErrors).toEqual([]);
  } finally {
    child.kill();
    await finished;
    await host.dispose();
  }
});

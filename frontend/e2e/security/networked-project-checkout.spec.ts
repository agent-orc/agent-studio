import { totp } from '../helpers/totp';
import { X509Certificate } from 'node:crypto';
import { spawn, spawnSync, type ChildProcess } from 'node:child_process';
import { closeSync, existsSync, mkdirSync, openSync, readFileSync } from 'node:fs';
import { basename, join, resolve } from 'node:path';
import { test, expect, type Page } from '@playwright/test';
import { setTheme } from '../helpers/theme';
import { openSidebarItem, openWorkspaceManagement } from '../helpers/studio-nav';

const results = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'networked-project-checkout');
const originUrl = 'https://github.com/agent-studio/first-run-e2e.git';

async function enroll(page: Page, workspace: string, role: 'coding' | 'review', recoveryCode: string): Promise<ChildProcess> {
  await page.goto('/#/workspace/settings/access');
  const access = page.getByTestId('access-area');
  await expect(access.getByTestId('access-runners')).toBeVisible();
  await access.getByTestId('access-enrollment-open').click();
  await access.getByTestId('access-enrollment-name').fill(`networked-${role}`);
  await access.getByTestId('access-enrollment-kind').selectOption(role);
  await access.getByTestId('access-enrollment-projects').getByLabel('All projects').check();
  const created = page.waitForResponse(response => response.url().endsWith('/api/auth/runner-enrollments')
    && response.request().method() === 'POST' && response.ok());
  await access.getByTestId('access-enrollment-create').click();
  const stepUp = page.getByRole('dialog', { name: 'Confirm this change' });
  await stepUp.getByLabel('Authenticator or recovery code').fill(recoveryCode);
  await stepUp.getByRole('button', { name: 'Confirm', exact: true }).click();
  const payload = await (await created).json() as { enrollmentCode: string; repositoryAccess: string };
  expect(payload.repositoryAccess).toBe(role === 'coding' ? 'write' : 'read');
  const code = payload.enrollmentCode;
  expect(code).toMatch(/^enr\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$/);
  const issued = access.getByTestId('access-enrollment-code');
  await expect(issued).toContainText(code);
  await issued.getByTestId('access-enrollment-code-done').click();
  await access.getByTestId('access-detail-panel').getByTestId('sidesheet-close').click();

  const repoRoot = resolve(__dirname, '../../..');
  const dll = join(repoRoot, 'runner/bin/e2e-publish/agent-host.dll');
  const config = join(workspace, `${role}-enrollment`);
  const cert = join(workspace, 'localhost.crt');
  const env = { ...process.env, RUNNER_ENROLLMENT_CONFIG_DIR: config, SSL_CERT_FILE: cert };
  const joined = spawnSync('dotnet', [dll, '--enroll', process.env.PW_BASE_URL!, code], {
    env, encoding: 'utf8', timeout: 30_000,
  });
  expect(joined.status, joined.stderr).toBe(0);
  const installation = readFileSync(join(config, 'installation.env'), 'utf8');
  const runnerId = installation.match(/^RUNNER_ID=(.+)$/m)?.[1];
  expect(runnerId).toBeTruthy();

  const work = join(workspace, `${role}-work`);
  const state = join(workspace, `${role}-state`);
  mkdirSync(work, { recursive: true });
  mkdirSync(state, { recursive: true });
  const fingerprint = new X509Certificate(readFileSync(cert)).fingerprint256.replaceAll(':', '');
  const bin = join(workspace, 'bin');
  const log = openSync(join(workspace, `${role}-runner.log`), 'a', 0o600);
  const child = spawn('dotnet', [dll, '--poll'], {
    env: {
      ...process.env, PATH: `${bin}:${process.env.PATH}`, SSL_CERT_FILE: cert,
      GIT_CONFIG_GLOBAL: join(workspace, 'gitconfig'),
      CODEX_HOME: join(workspace, 'config/codex'),
      CLAUDE_CONFIG_DIR: join(workspace, 'config/claude'),
      RUNNER_SERVER_URL: process.env.PW_BASE_URL!, RUNNER_ID: runnerId!,
      RUNNER_NAME: `networked-${role}`, RUNNER_HOSTNAME: 'networked-e2e-host',
      RUNNER_ROLE: role, RUNNER_AUTH_TOKEN_FILE: join(config, 'runner.token'),
      RUNNER_TLS_CERTIFICATE_SHA256: fingerprint,
      RUNNER_CODEX_CLI_BIN: join(bin, role === 'review' ? 'review/codex' : 'codex'),
      RUNNER_CLAUDE_CLI_BIN: join(bin, role === 'review' ? 'review/claude' : 'claude'),
      RUNNER_GIT_REMOTE: originUrl, RUNNER_GIT_PUSH_REMOTE: originUrl,
      RUNNER_WORKDIR: work, RUNNER_REVIEW_WORKDIR: join(workspace, 'review-attempts'),
      RUNNER_STATE_DIR: state, RUNNER_POLL_SECONDS: '1', RUNNER_HEARTBEAT_SECONDS: '2',
      RUNNER_CLAIM_MAX_LOAD_PER_CORE: '100', RUNNER_MAX_PARALLELISM: '1',
      RUNNER_HOST_CODING_SLOTS: role === 'coding' ? '1' : '0',
      RUNNER_HOST_REVIEW_SLOTS: role === 'review' ? '1' : '0',
      AGENT_STUDIO_CLEAN_CONTEXT_ROOT: join(workspace, `${role}-clean-context`),
      ...(role === 'review' ? { LD_PRELOAD: join(workspace, 'review-cpu-max.so') } : {}),
    },
    stdio: ['ignore', log, log],
  });
  closeSync(log);
  expect(child.pid).toBeTruthy();
  return child;
}

test('URL project creates a server checkout and its first coding card integrates', async ({ page }) => {
  test.setTimeout(16 * 60_000);
  page.setDefaultTimeout(30_000);
  const workspace = process.env.PW_E2E_WORKSPACE;
  expect(workspace).toBeTruthy();
  expect(existsSync(join(workspace!, 'first-run-origin.git'))).toBe(true);
  mkdirSync(results, { recursive: true });
  const children: ChildProcess[] = [];
  try {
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
    const recoveryCodes = (await gate.getByTestId('factor-recovery-codes').innerText()).trim().split(/\s+/);
    await gate.getByRole('button', { name: 'I stored the codes' }).click();
    await expect(gate).toHaveCount(0);

    children.push(await enroll(page, workspace!, 'coding', recoveryCodes[0]));
    children.push(await enroll(page, workspace!, 'review', recoveryCodes[1]));
    await page.waitForTimeout(12_000);

    await page.goto('/');
    const management = await openWorkspaceManagement(page);
    await management.locator('[data-testid="settings-workspace-row"][data-workspace-id="ws-default"]')
      .getByTestId('settings-workspace-add-project').click();
    const dialog = page.getByTestId('onboard-project-dialog');
    await expect(dialog).toBeVisible();
    await dialog.getByTestId('onboard-project-display-name').fill('Networked checkout proof');
    await dialog.getByTestId('onboard-project-short-code').fill('NCP');
    await dialog.getByTestId('onboard-project-repository-url').fill(originUrl);
    await expect(dialog).toContainText('Studio copies the code and chooses the folder');
    await expect(dialog.getByTestId('onboard-project-repository-choice-folder')).toHaveCount(0);
    await dialog.getByTestId('onboard-project-more').click();
    const runner = dialog.getByTestId('onboard-project-runner');
    await expect(runner.locator('option', { hasText: 'networked-coding' })).toBeAttached({ timeout: 60_000 });
    await runner.selectOption({ label: 'networked-coding' });
    // The runner of this fixture runs Codex.
    await dialog.getByTestId('onboard-project-agent').click();
    await page.getByTestId('onboard-project-agent-picker-cli-codex').click();
    await page.getByTestId('onboard-project-agent-picker-done').click();
    await expect(dialog.getByTestId('onboard-project-submit')).toBeEnabled();
    await dialog.getByTestId('onboard-project-submit').click();
    await expect(dialog.getByTestId('onboard-project-first-card')).toBeVisible({ timeout: 60_000 });
    await dialog.screenshot({ path: join(results, 'project-progress-done.png') });
    await dialog.getByTestId('onboard-project-open-settings').click();
    await expect(dialog).toHaveCount(0);
    await page.reload();

    await page.goto('/#/projects/networked-checkout-proof/settings/repository');
    const basics = page.getByTestId('project-basics-card');
    await expect(basics.getByTestId('project-basics-checkout-path'))
      .toHaveText(/repository-checkouts\/PROJ-\d+/, { timeout: 30_000 });
    const checkout = await basics.getByTestId('project-basics-checkout-path').innerText();
    expect(existsSync(join(checkout, '.git'))).toBe(true);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await basics.screenshot({ path: join(results, `project-checkout-${theme}.png`) });
    }
    await page.setViewportSize({ width: 390, height: 844 });
    await basics.screenshot({ path: join(results, 'project-checkout-390.png') });
    await page.setViewportSize({ width: 1440, height: 900 });

    await openSidebarItem(page, 'taskboard');
    await expect(page.getByTestId('studio-board-add-task')).toBeVisible();
    await page.getByTestId('studio-board-add-task').click();
    await page.getByTestId('create-title').fill('Networked checkout proof card');
    await page.getByTestId('create-project-select').selectOption({ label: 'Networked checkout proof' });
    await page.getByTestId('create-lane-2-ready').click();
    await page.getByTestId('create-prompt').fill('Create docs/project-overview.md with one sentence describing this demo repository.');
    await page.getByTestId('create-submit').click();
    await expect(page.getByTestId('create-submit')).toHaveCount(0);
    await page.getByText('Networked checkout proof card').first().click();
    await page.getByTestId('studio-triage-action-run-now').click();

    const bare = join(workspace!, 'first-run-origin.git');
    await expect.poll(() => {
      const read = spawnSync('/usr/bin/git', ['--git-dir', bare, 'show', 'main:docs/project-overview.md'],
        { encoding: 'utf8' });
      return read.status === 0 && read.stdout.includes('This small repository verifies the Studio setup journey.');
    }, { timeout: 12 * 60_000, intervals: [5_000] }).toBe(true);
    await page.screenshot({ path: join(results, 'first-card-integrated.png'), fullPage: true });
  } finally {
    for (const child of children) child.kill('SIGTERM');
  }
});

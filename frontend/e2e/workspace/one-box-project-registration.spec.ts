import { execFileSync, spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { join } from 'node:path';
import { once } from 'node:events';
import { expect, test, type APIResponse } from '@playwright/test';
import { totp } from '../helpers/totp';
import { openWorkspaceManagement } from '../helpers/studio-nav';

async function ok(response: APIResponse) {
  if (!response.ok()) throw new Error(`${response.status()} ${await response.text()}`);
  return response;
}

test.use({ trace: 'off' });

test('an owner registers the first repository and grants its coding host project access', async ({ page, baseURL }) => {
  test.skip(process.env.PW_PREBUILT !== '1' || process.env.PW_E2E_PROFILE !== 'project-registration',
    'Requires the isolated project registration profile.');
  test.setTimeout(180_000);
  page.setDefaultTimeout(40_000);
  page.on('pageerror', error => console.error('Studio page error', error.message));
  const workspace = process.env.PW_E2E_WORKSPACE!;
  const origin = `git://127.0.0.1:${process.env.PW_E2E_GIT_PORT}/demo.git`;
  const checkout = join(workspace, 'source');
  execFileSync('git', ['init', '-q', '-b', 'integration', checkout]);
  execFileSync('git', ['-C', checkout, '-c', 'user.name=Owner', '-c', 'user.email=owner@example.invalid',
    'commit', '-qm', 'Initial revision', '--allow-empty']);
  execFileSync('git', ['clone', '-q', '--bare', checkout, join(workspace, 'demo.git')]);
  const daemon = spawn('git', ['daemon', '--export-all', '--listen=127.0.0.1',
    `--port=${process.env.PW_E2E_GIT_PORT}`, `--base-path=${workspace}`, join(workspace, 'demo.git')]);
  try {
    await expect.poll(() => {
      try { return execFileSync('git', ['ls-remote', origin, 'refs/heads/integration'], { encoding: 'utf8' }); }
      catch { return ''; }
    }).toContain('refs/heads/integration');

    const ownerHeaders = { Origin: baseURL! };
    await ok(await page.request.post('/api/v1/studio/auth/bootstrap', { headers: ownerHeaders,
      data: { username: 'owner', password: randomBytes(32).toString('hex'), bootstrapCode: process.env.PW_E2E_OWNER_CODE } }));
    const factor = await (await ok(await page.request.post('/api/v1/studio/auth/totp/start', { headers: ownerHeaders }))).json();
    await ok(await page.request.post('/api/v1/studio/auth/totp/confirm', { headers: ownerHeaders, data: { code: totp(factor.secret) } }));

    const runner = 'onboarding-coding';
    const host = 'onboarding-host';
    const runnerRoute = `http://127.0.0.1:${process.env.PW_E2E_TASK_PORT}/api/v1/runners/${runner}`;
    const headers = { Authorization: `Bearer ${process.env.PW_E2E_RUNNER_TOKEN}`, 'X-Task-Protocol-Version': '2' };
    await ok(await page.request.put(runnerRoute, { headers, data: {
      name: 'Onboarding runner', hostId: host, instanceId: 'instance', runnerVersion: '1.0',
      protocolVersion: 2, capabilities: ['coding-executor'],
    } }));
    await ok(await page.request.put(runnerRoute + '/capabilities', { headers, data: {
      runnerId: runner, instanceId: 'instance', schemaVersion: 2, advertisedAt: new Date().toISOString(),
      freshForSeconds: 300, generation: 1, capabilities: [{ key: 'executor:coding', category: 'executor', status: 'ready' }],
    } }));

    const read = async (path: string) => (await ok(await page.request.get('/api/v1/' + path))).json();
    expect(await read('projects')).toEqual([]);
    expect(await read('workspaces')).toEqual([]);
    // The offline guard waits for the SignalR handshake before admitting writes.
    const handshake = page.waitForResponse(async response =>
      new URL(response.url()).pathname === '/hubs/v1/studio' && response.request().method() === 'GET'
      && response.ok() && (await response.text()).includes('{}\x1e'), { timeout: 60_000 });
    await page.goto('/#/workspace/settings/first-run');
    await handshake;
    await expect(page.getByTestId('offline-banner')).toBeHidden();
    await page.getByTestId('first-run-project').getByRole('button', { name: 'Create project' }).click();
    await page.getByTestId('onboard-project-dialog').getByRole('button', { name: 'Create workspace' }).click();
    await page.getByTestId('workspace-create-name').fill('Delivery');
    await page.getByTestId('workspace-create-submit').click();
    await expect(page.getByTestId('workspace-create-dialog')).toBeHidden();
    const [{ workspaceId }] = await read('workspaces');
    // Settings > Workspaces adds a project to a workspace from its row (AGT-5388).
    await (await openWorkspaceManagement(page)).getByRole('button', { name: 'Add project to Delivery', exact: true }).click();
    await page.getByTestId('onboard-project-workspace').selectOption({ label: 'Delivery' });
    await page.getByTestId('onboard-project-display-name').fill('Disposable repository');
    await page.getByTestId('onboard-project-short-code').fill('DEMO');
    await page.getByTestId('onboard-project-repository-url').fill(origin);
    await page.getByTestId('onboard-project-more').click();
    await page.getByTestId('onboard-project-runner').selectOption(runner);
    await page.getByTestId('onboard-project-integration-branch').fill('integration');
    if (process.env.JOB_RESULTS_DIR)
      await page.screenshot({ path: join(process.env.JOB_RESULTS_DIR, 'project-dialog--real.png') });
    await page.getByTestId('onboard-project-integration-branch').fill('invalid..branch');
    await page.getByTestId('onboard-project-submit').click();
    const dialog = page.getByTestId('onboard-project-dialog');
    await expect(dialog.getByRole('alert')).toHaveText('Enter a valid Git branch name.');
    await expect(page.getByTestId('onboard-project-integration-branch')).toBeFocused();
    expect(await read('projects')).toEqual([]);
    if (process.env.JOB_RESULTS_DIR)
      await dialog.getByRole('alert').screenshot({ path: join(process.env.JOB_RESULTS_DIR, 'rejected-branch--real.png') });
    await page.getByTestId('onboard-project-integration-branch').fill('integration');
    const receipt = page.waitForResponse(r => r.url().endsWith('/api/v1/projects/registrations') && r.request().method() === 'POST');
    await page.getByTestId('onboard-project-submit').click();
    const created = await receipt;
    expect(created.status(), await created.text()).toBe(201);
    expect(created.headers()['x-studio-backend']).toBe('studio-bff');
    const { projectId } = await created.json();
    await dialog.getByTestId('onboard-project-open-settings').click();
    await expect(dialog).toBeHidden();

    const replay = await page.request.post('/api/v1/projects/registrations', { headers: ownerHeaders,
      data: created.request().postDataJSON() });
    expect(replay.status()).toBe(200);
    await page.reload({ waitUntil: 'domcontentloaded' });
    const management = await openWorkspaceManagement(page);
    await expect(management.getByTestId('settings-workspace-row').filter({ hasText: 'Delivery' })
      .getByTestId('settings-project-row').filter({ hasText: 'Disposable repository' })).toBeVisible();
    expect(await read('projects')).toEqual([expect.objectContaining({
      projectId, workspaceId, name: 'Disposable repository', taskKeyPrefix: 'DEMO',
    })]);
    expect(await read(`projects/${projectId}/placement`)).toMatchObject({ pinnedRunnerId: runner, version: 1 });
    expect((await read(`projects/${projectId}/repository`)).registration).toMatchObject({
      projectId, repositoryUrl: origin, integrationRef: 'integration',
    });

    const policy = `hosts/${host}/project-policy`;
    expect((await page.request.get('/api/v1/' + policy)).status()).toBe(404);
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.locator(`[data-host-row="${runner}"]`).click();
    const capacity = page.getByTestId('remote-host-detail-toggle-capacity');
    if (await capacity.getAttribute('aria-expanded') !== 'true') await capacity.click();
    await page.getByTestId('remote-host-project-policy-mode').selectOption('selected');
    await page.getByTestId('remote-host-project-policy-ids').fill(projectId);
    await page.getByTestId('remote-host-project-policy-save').click();
    await expect(page.getByTestId('remote-host-project-policy')).toContainText(`Allowed projects: ${projectId}`);
    expect(await read(policy)).toMatchObject({ hostId: host, allowAllProjects: false, allowedProjectIds: [projectId] });
    if (process.env.JOB_RESULTS_DIR)
      await page.getByTestId('remote-host-project-policy').screenshot({ path: join(process.env.JOB_RESULTS_DIR, 'host-project-access--real.png') });
  } finally {
    if (daemon.exitCode === null && daemon.signalCode === null) {
      const stopped = once(daemon, 'exit');
      daemon.kill();
      await stopped;
    }
  }
});

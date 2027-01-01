import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type APIResponse } from '@playwright/test';
import { createFirstRunProofCard, FIRST_RUN_ORIGIN } from '../helpers/first-run-setup';
import { openWorkspaceManagement } from '../helpers/studio-nav';
import { totp } from '../helpers/totp';

const workspace = process.env.PW_E2E_WORKSPACE!;
const roles = ['distributed-runner', 'distributed-review-runner', 'distributed-integration-runner'];

test.use({ trace: 'off' });
test.describe.configure({ retries: 0 });

async function read(response: APIResponse) {
  expect(response.ok(), `${response.status()} ${await response.text()}`).toBeTruthy();
  return response.json();
}

test.afterEach(async ({}, info) => {
  if (info.status === info.expectedStatus) return;
  for (const log of ['coding-runner.log', 'review-runner.log', 'integration-runner.log', 'engine.log']) {
    const path = join(workspace, log);
    if (existsSync(path)) await info.attach(log, {
      body: readFileSync(path, 'utf8').slice(-14_000), contentType: 'text/plain',
    });
  }
});

test('Studio creates a reviewed card and the bound publisher advances the origin', async ({ page, baseURL }, info) => {
  test.skip(process.env.PW_PREBUILT !== '1' || process.env.PW_E2E_PROFILE !== 'one-box-publication',
    'Requires the isolated one-box publication profile.');
  test.setTimeout(360_000);
  const headers = { Origin: baseURL! };
  await read(await page.request.post('/api/v1/studio/auth/bootstrap', { headers, data: {
    username: 'owner', password: randomBytes(32).toString('hex'), bootstrapCode: process.env.PW_E2E_OWNER_CODE,
  } }));
  const factor = await read(await page.request.post('/api/v1/studio/auth/totp/start', { headers }));
  await read(await page.request.post('/api/v1/studio/auth/totp/confirm', { headers, data: { code: totp(factor.secret) } }));

  const get = async (path: string) => read(await page.request.get('/api/v1/' + path));
  await expect.poll(async () => (await get('management/remote-hosts')).map((host: { runnerId: string }) => host.runnerId),
    { timeout: 60_000 }).toEqual(expect.arrayContaining(roles));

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
  const [{ workspaceId }] = await get('workspaces');
  // AGT-5388: a project joins a workspace from Settings > Workspaces.
  const management = await openWorkspaceManagement(page);
  await management.locator(`[data-testid="settings-workspace-row"][data-workspace-id="${workspaceId}"]`)
    .getByTestId('settings-workspace-add-project').click();
  await page.getByTestId('onboard-project-workspace').selectOption({ label: 'Delivery' });
  await page.getByTestId('onboard-project-display-name').fill('Disposable reviewed project');
  await page.getByTestId('onboard-project-short-code').fill('DEMO');
  await page.getByTestId('onboard-project-repository-url').fill(FIRST_RUN_ORIGIN);
  await page.getByTestId('onboard-project-more').click();
  await page.getByTestId('onboard-project-runner').selectOption(roles[0]);
  const registered = page.waitForResponse(response => response.url().endsWith('/api/v1/projects/registrations')
    && response.request().method() === 'POST');
  await page.getByTestId('onboard-project-submit').click();
  const registration = await read(await registered);
  const projectId = registration.projectId as string;
  await page.getByTestId('onboard-project-open-settings').click();
  await expect(page.getByTestId('onboard-project-dialog')).toBeHidden();
  await page.goto('/#/workspace/settings/first-run');
  const reason = page.getByTestId('first-run-publisher-reason');
  await expect(reason).toContainText('Grant an integration host access to this project');
  await expect(page.getByTestId('first-run-create-proof')).toBeDisabled();
  const accessScreenshot = info.outputPath('publication-project-access.png');
  await page.screenshot({ path: accessScreenshot });
  await info.attach('publication-project-access', { path: accessScreenshot });

  // Exercise the same project policy endpoint that the Execution hosts editor uses.
  for (const host of roles) {
    await read(await page.request.put(`/api/v1/hosts/${host}/project-policy`, { headers, data: {
      allowAllProjects: false, allowedProjectIds: [projectId], expectedVersion: 0,
    } }));
  }
  const taskServer = `http://127.0.0.1:${process.env.PW_E2E_TASK_PORT}/api/v1`;
  const reviewHeaders = {
    Authorization: `Bearer ${process.env.PW_E2E_REVIEW_TOKEN}`, 'X-Task-Protocol-Version': '2',
  };
  const write = await page.request.post(`${taskServer}/runners/${roles[1]}/repository-credentials`, {
    headers: reviewHeaders, data: { access: 'write' },
  });
  expect(write.status()).toBe(403);
  const claim = await page.request.post(`${taskServer}/integrations/claims`, {
    headers: reviewHeaders, data: { runnerId: roles[1], instanceId: 'irrelevant' },
  });
  expect(claim.status()).toBe(403);
  expect(await claim.json()).toMatchObject({ code: 'runner-role-mismatch' });

  await expect(async () => {
    await page.getByTestId('first-run-refresh').click();
    await expect(reason).toBeHidden();
    await expect(page.getByTestId('first-run-git')).toHaveAttribute('data-state', 'ready', { timeout: 1500 });
    await expect(page.getByTestId('first-run-providers')).toHaveAttribute('data-state', 'ready', { timeout: 1500 });
  }).toPass({ timeout: 90_000, intervals: [3000] });
  const repository = await get(`projects/${projectId}/repository`);
  expect(repository.probes).toContainEqual(expect.objectContaining({
    runnerId: roles[1], admitted: true, verdict: 'admitted-read',
  }));

  const git = (...args: string[]) => execFileSync('git', ['--git-dir', join(workspace, 'first-run-origin.git'), ...args],
    { encoding: 'utf8' }).trim();
  const target = 'refs/heads/main';
  const base = git('rev-parse', target);
  const taskId = await createFirstRunProofCard(page);
  await expect(async () => {
    await page.getByTestId('first-run-refresh').click();
    await expect(page.getByTestId('first-run-proof')).toHaveAttribute('data-state', 'ready', { timeout: 2000 });
  }).toPass({ timeout: 180_000, intervals: [4000] });
  const commands = await get(`integrations?taskId=${encodeURIComponent(taskId)}`);
  expect(commands).toHaveLength(1);
  const tip = git('rev-parse', target);
  expect(tip).not.toBe(base);
  expect(commands[0]).toMatchObject({ status: 'integrated', integratedSha: tip, attempts: 1 });
  expect(commands[0].reviewAttemptId).toBeTruthy();
  expect(git('show', `${tip}:docs/project-overview.md`))
    .toContain('This small repository verifies the Studio setup journey.');
  expect(existsSync(join(workspace, 'review-push-attempts'))).toBe(false);
  console.log(`Published ${target} at ${tip} after review ${commands[0].reviewAttemptId}.`);
  await info.attach('published-target', { body: `${target} ${tip}\nReview ${commands[0].reviewAttemptId}\n`, contentType: 'text/plain' });
  const verifiedScreenshot = info.outputPath('publication-verified.png');
  await page.screenshot({ path: verifiedScreenshot });
  await info.attach('publication-verified', { path: verifiedScreenshot });
});

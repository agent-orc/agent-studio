import { expect, test } from '@playwright/test';
import { mkdir } from 'node:fs/promises';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

test('Project Settings copies provider trust and shows the exchange verdict', async ({ page, context }) => {
  const project = 'Agent Studio Worktree';
  const issuer = 'https://issuer.example/oidc';
  const subject = 'spiffe://studio.example/deploy/fixture-project/stage';
  const audience = 'urn:fixture:federation';
  const rule = JSON.stringify({ issuer, subject, audience }, null, 2);
  const inline = JSON.stringify({ keys: [{ kty: 'RSA', kid: 'fixture-key', alg: 'RS256' }] }, null, 2);
  await page.route('**/api/projects/*/workload-identity/targets', route => route.fulfill({ json: [
    { id: 'aws-stage', kind: 'aws', environment: 'stage', issuer, subject, audience, probeConfigured: false,
      credentialMode: 'stored-secret', credentialLifetime: 'long-lived',
      setup: [{ label: 'IAM role trust policy', text: rule }] },
    { id: 'cluster-stage', kind: 'kubernetes', environment: 'stage', issuer, subject, audience, probeConfigured: false,
      credentialMode: 'federated', credentialLifetime: 'short-lived',
      setup: [{ label: 'API server trust', text: rule }] },
    { id: 'model-stage', kind: 'openai', environment: 'stage', issuer, subject, audience, probeConfigured: true,
      setup: [{ label: 'OpenAI service account mapping', text: rule }, { label: 'Inline JWKS', text: inline }] },
  ] }));
  const runner = crypto.randomUUID();
  const lease = crypto.randomUUID();
  let refuse = false;
  await page.route('**/api/runner/workload-identity/probe', async route => {
    expect(route.request().headers()['authorization'] === `Bearer ${runner}`).toBeTruthy();
    const request = route.request().postDataJSON();
    expect(request.workload.leaseToken === lease).toBeTruthy();
    delete request.workload.leaseToken;
    expect(request).toEqual({
      target: 'model-stage', audience,
      workload: { kind: 'deploy-job', project, jobId: 'job-fixture' },
    });
    await route.fulfill({ json: refuse
      ? { accepted: false, reason: 'invalid_grant', targetStatus: 400 }
      : { accepted: true, reason: 'accepted', targetStatus: 200 } });
  });

  await context.grantPermissions(['clipboard-write', 'clipboard-read']);
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.goto('/#/projects/agent-studio-worktree/settings/deploy', { waitUntil: 'domcontentloaded' });
  const section = page.getByTestId('workload-trust-settings');
  await expect(section.getByRole('heading', { name: 'IAM role trust policy' })).toBeVisible();
  await expect(section.getByText('Stored secret (long-lived)', { exact: true })).toBeVisible();
  const picker = section.getByRole('combobox', { name: 'Federation target' });
  await picker.selectOption('1');
  await expect(section.getByText('Federated (short-lived)', { exact: true })).toBeVisible();
  await picker.selectOption('2');
  await expect(section.getByText(subject, { exact: true })).toBeVisible();
  await section.getByRole('button', { name: 'Copy Inline JWKS' }).click();
  await expect(section.getByRole('status')).toHaveText('Copied Inline JWKS.');
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(inline);

  for (const [theme, refused] of [['light', false], ['dark', true]] as const) {
    refuse = refused;
    await section.getByLabel('Deploy job ID').fill('job-fixture');
    await setTheme(page, theme);
    await section.getByLabel('Deploy lease token').fill(lease);
    await section.getByLabel('Runner credential').fill(runner);
    await section.getByRole('button', { name: 'Probe exchange' }).click();
    await expect(section.getByRole('status')).toContainText(refused ? 'invalid_grant (HTTP 400)' : 'Accepted');
    await expect(section.getByLabel('Deploy lease token')).toBeEmpty();
    await expect(section.getByLabel('Runner credential')).toBeEmpty();
    const results = process.env.JOB_RESULTS_DIR;
    if (results) {
      const directory = join(results, 'workload-identity');
      await mkdir(directory, { recursive: true });
      for (const [mode, index] of [['stored-secret', '0'], ['federated', '1']] as const) {
        await picker.selectOption(index);
        await section.screenshot({ path: join(directory, `deploy-${mode}-${theme}--mocked.png`) });
      }
      await picker.selectOption('2');
    }
  }
});

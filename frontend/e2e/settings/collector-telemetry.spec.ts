import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

test.use({ reducedMotion: 'reduce' });

test('An owner maps a discarded namespace from Installation operations', async ({ page }) => {
  const project = 'Token Economy';
  const cluster = 'hosting';
  const namespace = 'te-prod';
  const dropped = { cluster, namespace, count: 1 };
  let mappings: { cluster: string; namespace: string; project: string; environment: string }[] = [];
  const pageErrors: Error[] = [];
  const consoleErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error));
  page.on('console', message => {
    if (message.type() === 'error') consoleErrors.push(`${message.text()} (${message.location().url})`);
  });

  await stubMockedStudioSession(page, { projectName: project, workspaces: true });
  await page.route('**/api/projects/Token%20Economy/milestones*', route =>
    route.fulfill({ json: fixtureMilestoneList([]) }));
  await page.route('**/api/telemetry/collectors', route =>
    route.fulfill({ json: { activeClusters: [cluster], mappings, unmapped: [dropped] } }));
  await page.route('**/api/projects/Token%20Economy/environments', route =>
    route.fulfill({ json: { project, environments: [{ declaration: { id: 'production', name: 'Production' } }] } }));
  await page.route('**/api/telemetry/collectors/hosting/namespaces/te-prod', async route => {
    expect(route.request().method()).toBe('PUT');
    expect(route.request().postDataJSON()).toEqual({ project, environment: 'production' });
    mappings = [{ cluster, namespace, project, environment: 'production' }];
    await route.fulfill({ status: 204 });
  });
  const mockSecret = ['collector', 'fixture', 'only'].join('-');
  await page.route('**/api/telemetry/collectors/preview/credential', route =>
    route.fulfill({ json: { cluster: 'preview', secret: mockSecret,
      metricsEndpoint: 'https://studio.example/api/telemetry/otlp/v1/metrics' } }));

  await page.goto('/#/workspace/settings/operations');
  const panel = page.getByTestId('collector-telemetry');
  const addMapping = panel.getByRole('link', { name: 'Add or edit mapping' });
  await expect(panel.getByText('te-prod · hosting · 1 discarded')).toBeVisible();
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
  await addMapping.click();
  await expect(panel.getByLabel('Cluster', { exact: true })).toBeFocused();
  await expect(panel.getByLabel('Cluster', { exact: true })).toHaveValue(cluster);
  await expect(panel.getByLabel('Namespace', { exact: true })).toHaveValue(namespace);
  await panel.getByRole('combobox', { name: 'Project', exact: true }).selectOption(project);
  await panel.getByRole('combobox', { name: 'Environment', exact: true }).selectOption('production');
  await panel.getByRole('button', { name: 'Save mapping' }).click();
  await expect(panel.getByText('te-prod · hosting → Token Economy / production')).toBeVisible();
  await panel.getByRole('button', { name: 'Rotate credential for hosting' }).click();
  const confirm = page.getByTestId('confirm-dialog');
  await expect(confirm.getByText('Collectors for hosting will need the replacement token to resume sending metrics.')).toBeVisible();
  await confirm.getByTestId('confirm-dialog-cancel').click();
  await expect(confirm).toHaveCount(0);

  await panel.getByTestId('collector-new-cluster').fill('preview');
  await panel.getByTestId('collector-issue').click();
  await expect(panel.getByTestId('collector-issued-token')).toHaveValue(mockSecret);
  await panel.getByRole('button', { name: 'Hide credential' }).click();
  await expect(panel.getByTestId('collector-issued-token')).toHaveCount(0);

  const results = process.env.JOB_RESULTS_DIR ?? 'test-results';
  mkdirSync(results, { recursive: true });
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const overflow = await panel.evaluate(element => element.scrollWidth > element.clientWidth);
      expect(overflow).toBe(false);
      await panel.screenshot({ path: join(results, `collector-telemetry-${viewport.width}-${theme}.png`) });
    }
  }
  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

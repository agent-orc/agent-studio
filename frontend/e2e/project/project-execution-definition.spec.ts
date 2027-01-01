import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { setTheme } from '../helpers/theme';

test('Execution settings show unused-cache warning and justified override guard in both themes', async ({ page }) => {
  const project = 'cache-demo';
  await page.setViewportSize({ width: 1400, height: 1200 });
  await page.route('**/api/**', route => route.fulfill({ json: [] }));
  await page.route(/\/api\/v1\/studio\/board/, route => route.fulfill({ json: {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
    failedPickup: [], codeNotComplete: [], review: [], autoReview: [],
    humanReview: [], completed: [], archive: [],
  } }));
  await page.route('**/api/v1/studio/auth/status', route => route.fulfill({ json: {
    profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
  } }));
  await page.route('**/api/watch-paths**', route => route.fulfill({ json: [
    { name: project, path: '/tasks', rootPath: '/repo', repositoryPath: '/repo' },
  ] }));
  await page.route(`**/api/projects/${project}/workbenches**`, route =>
    route.fulfill({ json: { items: [] } }));
  await page.route(`**/api/projects/${project}/execution`, route => route.fulfill({ json: {
    repositoryDefinition: 'schemaVersion: 1\nstack: [dotnet]',
    definitionSha256: '1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef',
    valid: true,
    issues: [],
    preparationWarnings: [{
          code: 'cache-block-unused',
          block: 'nuget',
          consecutiveRuns: 3,
          message: `The nuget block of ${project} is bound but unused for 3 consecutive preparations; the prepare script redirects or unsets NUGET_PACKAGES.`,
    }],
    lastManifest: {
      completedAtUtc: '2026-09-19T01:00:00Z', durationMs: 100, succeeded: true,
      caches: [{ block: 'nuget', key: 'abcdef1234567890', state: 'unused', unusedRunCount: 3 }],
    },
    override: null,
    source: 'subject-commit',
  } }));
  await page.route(`**/api/projects/${project}/execution/proposal-preview`, route => route.fulfill({ json: {
    definition: 'schemaVersion: 2\nproject:\n  id: cache-demo\nstack: [dotnet]\ncommands:\n  prepare: .agent-studio/prepare\n  build: [dotnet build]\n  test: [dotnet test]\n',
    prepareScript: '#!/bin/sh\ndotnet restore\n',
    detectedStacks: ['dotnet'],
    reasoning: 'Stack detection found dotnet.',
    reviewCommands: { build: ['dotnet build'], test: ['dotnet test'], lint: [] },
  } }));
  await page.route(`**/api/projects/${project}/execution/proposal`, route => route.fulfill({ json: {
    taskId: 'AGT-preview',
  } }));
  const settings = {
    autoCommit: true, crashRecoveryEnabled: true, autoPushStrategy: 'never',
    pickupMode: 'manual', executionLocation: 'local', integrationBranch: 'develop',
  };
  await page.route('**/api/projects/settings*', route => route.fulfill({ json: { [project]: settings } }));
  await page.route(`**/api/projects/${project}/snapshot`, route => route.fulfill({ json: { settings } }));
  await page.route('**/api/v1/studio/runner/status**', route => route.fulfill({ json: { projects: {} } }));
  await page.route('**/api/cli/usage**', route => route.fulfill({ json: { items: [] } }));
  await page.route('**/api/cli/quota**', route => route.fulfill({ json: { snapshots: [] } }));
  await page.addInitScript(projectName => {
    localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
      v: 1,
      tabs: [{ kind: 'board', projectName: '__all__' }, { kind: 'hub', projectName, section: 'settings/execution' }],
      activeKey: `hub:${projectName}`,
    }));
  }, project);
  await page.goto('/');
  const startupError = page.getByTestId('error-dialog');
  await startupError.waitFor({ state: 'visible', timeout: 5000 }).catch(() => {});
  if (await startupError.isVisible()) {
    await startupError.getByRole('button', { name: 'Close' }).click();
  }
  await page.getByRole('tab', { name: /cache-demo.*Settings/ }).click();
  const execution = page.getByTestId('project-execution-definition');
  await expect(execution).toBeVisible();
  await expect(execution.getByText('Valid repository definition')).toBeVisible();
  await expect(execution.getByTestId('execution-repository-definition')).toContainText('schemaVersion: 1');
  await expect(execution.getByTestId('execution-preparation-warnings'))
    .toContainText('redirects or unsets NUGET_PACKAGES');
  await execution.getByTestId('execution-preview-definition').click();
  const preview = execution.getByTestId('execution-definition-preview');
  await expect(preview).toContainText('Build profile for dotnet');
  await expect(preview).toContainText('dotnet build');
  await expect(preview).toContainText('dotnet test');
  await expect(preview).toContainText('schemaVersion: 2');
  await expect(execution.getByTestId('execution-create-proposal')).toBeVisible();
  await execution.getByTestId('execution-create-proposal').click();
  await expect(execution).toContainText('Proposal card AGT-preview is ready for review.');

  const save = execution.getByTestId('execution-save-override');
  await execution.getByText('Justified operator override').click();
  await expect(save).toBeDisabled();
  await execution.getByTestId('execution-override-justification')
    .fill('Temporary compatibility exception while the repository change is reviewed.');
  await expect(save).toBeEnabled();

  const results = process.env['JOB_RESULTS_DIR'];
  expect(results, 'JOB_RESULTS_DIR is required for durable task evidence').toBeTruthy();
  mkdirSync(results!, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await execution.screenshot({ path: join(results!, `execution-settings-build-profile-${theme}--mocked.png`) });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  await preview.scrollIntoViewIfNeeded();
  await preview.screenshot({ path: join(results!, 'execution-settings-build-profile-390px--mocked.png') });
});

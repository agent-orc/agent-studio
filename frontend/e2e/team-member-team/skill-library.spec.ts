import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { expect, test } from '../fixtures/dev-backend';
import { setTheme } from '../helpers/theme';
import type { SkillLibraryDetail, SkillLibraryEntry, SkillRevisionProposal } from '../../src/app/features/team-member-team/skill-library/skill-library.model';

/**
 * AGT-5076: the Skill library lists the skill packages the isolated backend delivers
 * (read from the embedded sidecars through the validator) and opens one skill's detail.
 * A fresh workspace has no recorded runs, so the real detail reads "Not used yet"; a
 * second pass adds package errors to the real list and two cards and a project pin
 * (AGT-5258) to the real detail to capture the error row and the used, pinned state.
 */
const resultsDir = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'skill-library');

async function capture(page: Page, library: Locator, name: string, focus?: Locator): Promise<void> {
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.mouse.move(0, 0);
      expect(await library.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      const detail = library.getByTestId('skill-detail');
      if (focus) await focus.evaluate(element => element.scrollIntoView({ block: 'start' }));
      else if (width === 390) await detail.evaluate(element => element.scrollIntoView({ block: 'start' }));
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
  await page.goto(`/#/workspace/team?tab=manage&workspace=${encodeURIComponent(workspace.id)}`, { waitUntil: 'domcontentloaded' });
  await page.getByRole('button', { name: 'Skills', exact: true }).click();
  await expect(page).toHaveURL(/#\/workspace\/team\/skills/);

  const library = page.getByTestId('skill-library');
  await expect(library.getByRole('heading', { name: 'Skill library', exact: true })).toBeVisible();
  const angular = library.getByTestId('skill-row-studio/angular');
  const dotnet = library.getByTestId('skill-row-studio/dotnet');
  await expect(angular).toContainText('v1.0.0');
  await expect(dotnet).toContainText('Released');
  const installed = await library.locator('[data-testid^="skill-row-"]').count();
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
  await expect(detail.getByTestId('skill-unpinned')).toHaveText(/No project pins this skill/);
  await expect(detail.getByText('Released', { exact: true })).toBeVisible();
  await capture(page, library, 'unused');

  // The used state: the real list with package errors added, and the real detail with two cards added.
  await page.route(url => url.pathname.endsWith(`/workspaces/${workspace.id}/skills`), async route => {
    const real = await route.fetch();
    const body = await real.json() as SkillLibraryEntry[];
    for (const entry of body) {
      if (entry.id === 'studio/angular') entry.status = 'candidate';
      if (entry.id === 'studio/design') entry.status = 'paused';
    }
    body.push({ package: 'studio-broken', id: null, kind: null, version: null, ownerRoleId: null, roles: [], paths: [], modes: [],
      error: 'schemaVersion must be 1.' });
    body.push({ package: 'studio-duplicate', id: null, kind: null, version: null, ownerRoleId: null, roles: [], paths: [], modes: [],
      error: 'duplicate-skill-id' });
    await route.fulfill({ response: real, json: body });
  });
  await page.route(url => url.pathname.endsWith('/skills/studio/angular'), async route => {
    const real = await route.fetch();
    const body = await real.json() as SkillLibraryDetail;
    body.skill.status = 'candidate';
    body.usage = [
      { projectId: 'demo-app', projectName: 'Demo App', cardKey: 'DEMO-42', title: 'Skill library list and detail panel',
        state: 'Review', lastUsedUtc: '2026-12-18T15:20:00Z', runs: 2, versions: ['1.0.0'] },
      { projectId: 'demo-app', projectName: 'Demo App', cardKey: 'DEMO-37', title: 'Team catalog comparison view',
        state: 'Completed', lastUsedUtc: '2026-12-15T09:05:00Z', runs: 1, versions: ['1.0.0'] },
    ];
    // AGT-5258: a read-only project pin of the skill.
    body.pins = [
      { projectId: 'demo-app', projectName: 'Demo App', version: '1.0.0',
        digest: '3f9a1c27be04d58e6a71c0f2d93b4e85a6c17f02e9d4b38a5c61e70f2a9d8b4c3', setBy: 'human:Ada Owner',
        setAtUtc: '2026-12-20T08:40:00Z' },
    ];
    await route.fulfill({ response: real, json: body });
  });
  await page.reload({ waitUntil: 'domcontentloaded' });
  const broken = library.getByTestId('skill-row-studio-broken');
  await expect(broken).toContainText('Package error');
  await expect(broken).toContainText('schemaVersion must be 1.');
  await expect(library.getByRole('heading', { name: `${installed + 2} skill packages · 2 with errors` })).toBeVisible();
  await expect(angular).toContainText('Candidate');
  await expect(library.getByTestId('skill-row-studio/design')).toContainText('Paused');
  await angular.getByRole('button').click();
  await expect(detail).toContainText('Candidate');
  await expect(detail.getByRole('heading', { name: 'studio/angular', exact: true })).toBeVisible();
  const usage = detail.getByTestId('skill-usage');
  await expect(usage.getByRole('listitem')).toHaveCount(2);
  await expect(usage.getByRole('listitem').first()).toContainText('DEMO-42');
  const pin = detail.getByTestId('skill-pin-demo-app');
  await expect(pin).toContainText('Demo App');
  await expect(pin).toContainText('v1.0.0 · 3f9a1c27be04');
  await expect(pin).toContainText('Set by human:Ada Owner');
  await expect(pin.getByRole('button')).toHaveCount(0);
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

/**
 * AGT-5267: review findings that name a skill appear under their version, and "Propose revision"
 * previews a card for the owner role. The detail and preview add one finding to the real answers;
 * confirmation creates a real card through the isolated backend's task API.
 */
test('Skill library findings preview a revision card and create it through the task API', async ({ page, devBackend }) => {
  test.setTimeout(120_000);
  mkdirSync(resultsDir, { recursive: true });
  const errors: string[] = [];
  page.on('pageerror', failure => errors.push(failure.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });

  const headers = { 'X-Client-Id': 'local-default' };
  const [workspace] = await (await fetch(`${devBackend.baseUrl}/api/workspaces`, { headers })).json() as { id: string }[];
  const projects = await (await fetch(`${devBackend.baseUrl}/api/projects`, { headers })).json() as { id: string; displayName: string; workspaceId: string }[];
  const project = projects.find(entry => entry.workspaceId === workspace.id) ?? projects[0];
  expect(project).toBeDefined();

  await page.route(url => url.pathname.endsWith('/skills/studio/dotnet'), async route => {
    const real = await route.fetch();
    const body = await real.json() as SkillLibraryDetail;
    body.findings = [{ version: '1.0.0', digests: ['sha256:' + 'b'.repeat(64)], findings: [{
      projectId: project.id, projectName: project.displayName, cardKey: 'DEMO-51', aspect: 'code-quality',
      section: 'Durable writes', subject: 'backend/Features/Tasks/TaskStore.cs Save', contract: 'State files are written atomically',
      violation: 'The skill advises File.WriteAllText for task state, which tears on a crash.',
      evidence: 'backend/Features/Tasks/TaskStore.cs:88', atUtc: '2026-12-20T09:40:00Z',
    }] }];
    await route.fulfill({ response: real, json: body });
  });
  await page.route(url => url.pathname.endsWith('/skills/studio/dotnet/revision-proposal'), route => route.fulfill({ json: {
    skillId: 'studio/dotnet', version: '1.0.0', ownerRoleId: 'quality-lead',
    title: 'Revise skill studio/dotnet 1.0.0 for 1 review finding',
    summary: 'Review findings name version 1.0.0 of skill studio/dotnet.',
    promptMarkdown: '## Goal\n\nTriage the review findings on version 1.0.0 of skill `studio/dotnet`.\n\n## Skill\n\n- Owner role: `quality-lead`',
    findings: 1, projects: [{ id: project.id, name: project.displayName, findings: 1 }],
  } satisfies SkillRevisionProposal }));

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/workspace/team?tab=manage&workspace=${encodeURIComponent(workspace.id)}`, { waitUntil: 'domcontentloaded' });
  await page.getByRole('button', { name: 'Skills', exact: true }).click();
  const library = page.getByTestId('skill-library');
  await library.getByTestId('skill-row-studio/dotnet').getByRole('button').click();
  const detail = library.getByTestId('skill-detail');
  const group = detail.getByTestId('skill-findings-1.0.0');
  await expect(group).toContainText('v1.0.0 · 1 finding');
  await expect(group).toContainText('Durable writes');
  await expect(group).toContainText('DEMO-51');

  await group.getByRole('button', { name: 'Propose revision' }).click();
  const preview = detail.getByTestId('skill-revision-preview');
  await expect(preview).toContainText('quality-lead');
  await expect(preview).toContainText('Revise skill studio/dotnet 1.0.0 for 1 review finding');
  await expect(preview.getByRole('heading', { name: 'Revision card preview' })).toBeFocused();
  await capture(page, library, 'findings', detail.getByTestId('skill-findings'));
  await capture(page, library, 'revision-preview', preview);

  const created = page.waitForResponse(response => response.url().endsWith('/api/tasks') && response.request().method() === 'POST');
  await preview.getByRole('button', { name: 'Create card' }).click();
  const response = await created;
  expect(response.ok()).toBe(true);
  expect(response.request().postDataJSON()).toMatchObject({ watchPath: project.id, targetState: '0-backlog' });
  await expect(detail.getByTestId('skill-revision-created')).toContainText('Revision card created in Backlog.');

  expect(errors).toEqual([]);
});

import { mkdirSync } from 'node:fs';
import { basename, join } from 'node:path';
import { expect, test, type APIResponse, type Locator, type Page } from '@playwright/test';
import { setTheme } from '../helpers/theme';
import { totp } from '../helpers/totp';
import type { TeamDefinition, TeamEditorState, TeamPublication } from '../../src/app/features/team-member-team/team-editor.model';

interface CreatedMember { instanceId: string; handle: string }
interface Workspace { id: string; displayName: string; projects: { id: string; displayName: string }[] }

const screenshots = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'team-editor');

async function json<T>(response: APIResponse): Promise<T> {
  const body = await response.text();
  expect(response.ok(), `${response.status()} ${response.url()} ${body}`).toBe(true);
  return JSON.parse(body) as T;
}

async function dragConnection(page: Page, from: string, to: string) {
  const port = page.getByTestId(`team-connect-${from}`);
  const target = page.getByTestId(`team-node-${to}`);
  await target.scrollIntoViewIfNeeded();
  await port.scrollIntoViewIfNeeded();
  const start = (await port.boundingBox())!;
  const end = (await target.boundingBox())!;
  await page.mouse.move(start.x + start.width / 2, start.y + start.height / 2);
  await page.mouse.down();
  await page.mouse.move(end.x + end.width / 2, end.y + end.height / 2, { steps: 12 });
  await page.mouse.up();
  const form = page.getByTestId('team-relation-form');
  await expect(form.getByLabel('Destination')).toHaveValue(to);
  await form.getByLabel('Relation kind').selectOption('reports-to');
  await form.getByRole('button', { name: 'Save relation' }).click();
}

async function capture(page: Page, editor: Locator, selected: string) {
  mkdirSync(screenshots, { recursive: true });
  for (const width of [1440, 1024, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    const mobile = width === 390;
    if (mobile) await expect(editor.getByTestId('team-canvas')).toBeHidden();
    else await expect(editor.getByTestId('team-canvas')).toBeVisible();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.mouse.move(0, 0);
      await editor.evaluate(element => element.scrollIntoView({ block: 'start' }));
      expect(await editor.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await expect(editor.getByRole('button', { name: 'Check', exact: true })).toBeInViewport();
      await expect(editor.getByRole('button', { name: 'Publish', exact: true })).toBeInViewport();
      if (width === 1024) continue;
      await page.screenshot({ path: join(screenshots, `team-editor-${width}-${theme}.png`), animations: 'disabled' });
      if (mobile) {
        await editor.getByTestId(`team-outline-${selected}`).click();
        const inspector = editor.getByTestId('team-member-inspector');
        await expect(inspector.getByRole('heading', { name: 'Avery Chen' })).toBeInViewport();
        await expect(inspector.getByRole('combobox', { name: 'Decision right', exact: true })).toHaveValue('with-second-opinion');
        await inspector.getByRole('combobox', { name: 'Decision right', exact: true }).evaluate(field => field.scrollIntoView({ block: 'end' }));
        await page.screenshot({ path: join(screenshots, `team-editor-390-${theme}-member.png`), animations: 'disabled' });
      }
    }
  }
}

test.describe.configure({ retries: 0 });

test('the owner checks and publishes a project team and sees both members of a hierarchy cycle', async ({ page }) => {
  test.skip(process.env.PW_E2E_PROFILE !== 'team-editor', 'Requires the isolated networked demo profile.');
  test.setTimeout(150_000);
  const errors: string[] = [];
  page.on('pageerror', failure => errors.push(failure.message));
  const workspacePath = process.env.PW_E2E_WORKSPACE!;
  const authHeaders = { 'Sec-Fetch-Site': 'same-origin' };
  const { csrfToken } = await json<{ csrfToken: string }>(await page.request.post('/api/auth/bootstrap', {
    headers: authHeaders,
    data: { username: 'team-owner', displayName: 'Morgan Ellis', password: ['a', 'long', 'local', 'owner', 'passphrase'].join('-'),
      bootstrapCode: `${basename(workspacePath)}-owner-code` },
  }));
  const headers = { ...authHeaders, 'X-CSRF-Token': csrfToken };
  const { secret } = await json<{ secret: string }>(await page.request.post('/api/auth/totp/start', { headers }));
  const { recoveryCodes } = await json<{ recoveryCodes: string[] }>(await page.request.post('/api/auth/totp/confirm', {
    headers, data: { code: totp(secret) },
  }));
  const workspaces = await json<Workspace[]>(await page.request.get('/api/v1/workspaces'));
  const workspace = workspaces.find(item => item.projects.some(project => project.displayName === 'Demo App'))!;
  const project = workspace.projects.find(item => item.displayName === 'Demo App')!;
  const scope = { workspaceId: workspace.id, projectId: project.id };
  const projectRoute = `/api/projects/${project.id}/team`;
  const workspaceRoute = `/api/workspaces/${workspace.id}/team`;

  async function activate(roleId: string, displayName: string, recoveryIndex: number, place: { kind: string; id: string }) {
    const verified = await page.request.post('/api/auth/step-up', { headers, data: { code: recoveryCodes[recoveryIndex] } });
    expect(verified.ok(), await verified.text()).toBe(true);
    return json<CreatedMember>(await page.request.post(`/api/workspaces/${workspace.id}/team-members/instances`, {
      headers, data: { roleId, displayName, place },
    }));
  }

  const place = { kind: 'project', id: project.id };
  const cost = await activate('cost-controller', 'Avery Chen', 0, place);
  const editor = await activate('documentation-editor', 'Ellis Ward', 1, place);
  const lead = await activate('chief-of-staff', 'Rowan Bell', 2, { kind: 'workspace', id: workspace.id });
  const workspaceVersion = await json<TeamPublication>(await page.request.post(workspaceRoute + '/publish', { headers, data: {
    baseVersion: null, definition: { schemaVersion: 1, members: [lead.instanceId], relations: [], rights: [] },
  } }));
  const initial: TeamDefinition = {
    schemaVersion: 1, members: [cost.instanceId, lead.instanceId, editor.instanceId],
    relations: [
      { kind: 'reports-to', from: editor.instanceId, to: lead.instanceId },
      { kind: 'informs', from: cost.instanceId, to: editor.instanceId, what: 'report', when: 'After the weekly cost review' },
      { kind: 'second-opinion-for', from: editor.instanceId, to: cost.instanceId },
      { kind: 'decides-disputes-of', from: lead.instanceId, to: editor.instanceId },
    ],
    rights: [{ decisionKind: 'team-member.report.publish', holder: editor.handle, right: 'upward-only', team: scope }],
  };
  const initialVersion = await json<TeamPublication>(await page.request.post(projectRoute + '/publish', {
    headers, data: { baseVersion: null, definition: initial },
  }));

  await page.setViewportSize({ width: 1440, height: 960 });
  await page.goto(`/#/workspace/team?workspace=${encodeURIComponent(workspace.id)}`);
  await page.getByRole('button', { name: 'Edit Demo App team', exact: true }).click();
  const surface = page.getByTestId('team-editor');
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
  const currentVersion = surface.getByTestId('active-team-version');
  await expect(currentVersion).toHaveAttribute('title', initialVersion.version);
  await dragConnection(page, cost.instanceId, lead.instanceId);
  const rights = surface.getByTestId('team-member-inspector');
  await rights.getByLabel('Decision kind').selectOption('team.hire');
  await expect(rights.getByRole('combobox', { name: 'Decision right', exact: true })).toBeDisabled();
  await rights.getByLabel('Decision kind').selectOption('team-member.report.publish');
  await rights.getByRole('combobox', { name: 'Decision right', exact: true }).selectOption('with-second-opinion');
  await expect(surface.getByText('Unpublished draft')).toBeVisible();
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(surface.getByRole('region', { name: 'Draft check' })).toContainText('No errors or warnings');
  await surface.getByRole('button', { name: 'Publish', exact: true }).click();
  await expect(surface.getByText('Version published')).toBeVisible();
  const version = (await currentVersion.getAttribute('title'))!;
  expect(version).not.toBe(initialVersion.version);
  const read = await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers }));
  expect(read.version).toBe(version);
  expect(read.definition.rights).toContainEqual({ decisionKind: 'team-member.report.publish', right: 'with-second-opinion',
    holder: cost.handle, team: scope });
  const communication = surface.getByRole('checkbox', { name: 'Communication', exact: true });
  await communication.click();
  await expect(communication).not.toBeChecked();
  await communication.click();
  await capture(page, surface, cost.instanceId);

  await page.setViewportSize({ width: 1440, height: 960 });
  await dragConnection(page, lead.instanceId, cost.instanceId);
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(surface.getByRole('region', { name: 'Draft check' })).toContainText('Fix errors before publishing');
  for (const member of [lead, cost]) {
    await expect(surface.getByTestId(`team-node-${member.instanceId}`)).toContainText('1 error');
  }
  await expect(surface.getByRole('button', { name: 'Publish', exact: true })).toBeDisabled();
  expect((await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers }))).version).toBe(version);

  await surface.getByRole('button', { name: 'Team', exact: true }).click();
  await page.getByRole('button', { name: 'Edit workspace team' }).click();
  await expect(currentVersion).toHaveAttribute('title', workspaceVersion.version);
  await surface.getByRole('button', { name: 'Add team member' }).click();
  await surface.getByLabel('Agent role').selectOption('cost-controller');
  await surface.getByLabel('Existing team member').selectOption(cost.instanceId);
  await surface.getByRole('button', { name: 'Add to draft' }).click();
  await expect(surface.getByTestId(`team-node-${cost.instanceId}`)).toBeVisible();
  await surface.getByRole('button', { name: 'Remove team member' }).click();
  await expect(surface.getByTestId(`team-node-${cost.instanceId}`)).toHaveCount(0);
  const verified = await page.request.post('/api/auth/step-up', { headers, data: { code: recoveryCodes[3] } });
  expect(verified.ok(), await verified.text()).toBe(true);
  await surface.getByRole('button', { name: 'Add team member' }).click();
  await surface.getByLabel('Agent role').selectOption('documentation-editor');
  await surface.getByRole('button', { name: 'Activate and add' }).click();
  const inspector = surface.getByTestId('team-member-inspector');
  await expect(inspector.getByRole('heading', { name: 'Quinn', exact: true })).toBeVisible();
  await expect(inspector.getByText('Documentation editor', { exact: true })).toBeVisible();
  expect(errors).toEqual([]);
});

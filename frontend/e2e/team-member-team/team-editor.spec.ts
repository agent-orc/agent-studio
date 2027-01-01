import { readStudioHint } from '../helpers/studio-hint';
import { mkdirSync } from 'node:fs';
import { createServer } from 'node:http';
import { basename, join } from 'node:path';
import { expect, test, type APIResponse, type Locator, type Page } from '@playwright/test';
import { setTheme } from '../helpers/theme';
import { openWorkspaceManagement } from '../helpers/studio-nav';
import { purposeOf } from '../helpers/step-up';
import { totp } from '../helpers/totp';
import type { TeamDefinition, TeamEditorState, TeamPublication } from '../../src/app/features/team-member-team/team-editor.model';

interface CreatedMember { instanceId: string; handle: string }
interface Workspace { id: string; displayName: string; projects: { id: string; displayName: string }[] }

/** Opens a page from the Manage tab of the Team page; a project row needs its project first. */
async function openManaged(page: Page, button: string, project?: string): Promise<void> {
  await page.getByRole('group', { name: 'Team page' }).getByRole('button', { name: 'Manage', exact: true }).click();
  if (project) await page.getByTestId('manage-project').selectOption({ label: project });
  await page.getByRole('button', { name: button, exact: true }).click();
}

const screenshots = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'team-editor');

async function json<T>(response: APIResponse): Promise<T> {
  const body = await response.text();
  expect(response.ok(), `${response.status()} ${response.url()} ${body}`).toBe(true);
  return JSON.parse(body) as T;
}

/** The refused change is named above the code field; the code admits only that change. */
async function confirmStepUp(scope: Locator, code: string, sentence: string) {
  await expect(scope.getByTestId('step-up-action')).toContainText(sentence);
  await scope.getByLabel('Authenticator or recovery code').fill(code);
  await scope.getByRole('button', { name: 'Verify code' }).click();
  await expect(scope.getByRole('alert')).toHaveCount(0);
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
        await inspector.getByLabel('Decision kind').selectOption('team-member.report.publish');
        await expect(inspector.getByRole('combobox', { name: 'Decision right', exact: true })).toHaveValue('with-second-opinion');
        await inspector.getByRole('combobox', { name: 'Decision right', exact: true }).evaluate(field => field.scrollIntoView({ block: 'end' }));
        await page.screenshot({ path: join(screenshots, `team-editor-390-${theme}-member.png`), animations: 'disabled' });
      }
    }
  }
}

async function capturePanel(page: Page, panel: Locator, name: string) {
  mkdirSync(screenshots, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.mouse.move(0, 0);
    await panel.screenshot({ path: join(screenshots, `${name}-${theme}.png`), animations: 'disabled' });
  }
  await setTheme(page, 'light');
}

async function captureAcceptance(page: Page, editor: Locator, target: Locator, name: string) {
  mkdirSync(screenshots, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.mouse.move(0, 0);
      await target.evaluate(element => element.scrollIntoView({ block: 'center' }));
      expect(await editor.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await page.screenshot({ path: join(screenshots, `${name}-${width}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 960 });
  await setTheme(page, 'light');
}

async function saveTemplate(editor: Locator, version: number) {
  await editor.getByRole('button', { name: 'Save as template', exact: true }).click();
  await editor.getByLabel('Template name').fill('Delivery team');
  await editor.getByRole('button', { name: 'Save template version' }).click();
  await expect(editor.getByRole('status').filter({ hasText: `Saved Delivery team · v${version}.` })).toBeVisible();
}

async function captureCatalog(page: Page, catalog: Locator) {
  const directory = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'team-catalog');
  mkdirSync(directory, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.mouse.move(0, 0);
      await catalog.getByRole('heading', { name: 'Team catalog', exact: true }).scrollIntoViewIfNeeded();
      expect(await catalog.evaluate(el => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
      await page.screenshot({
        path: join(directory, `team-catalog-${width}-${theme}.png`), animations: 'disabled',
      });
      if (width === 390) {
        const compare = catalog.getByRole('region', { name: 'Comparison results' });
        await compare.evaluate(element => element.scrollIntoView({ block: 'center' }));
        await expect(compare.getByRole('heading')).toBeInViewport();
        await page.screenshot({
          path: join(directory, `team-catalog-${width}-${theme}-comparison.png`), animations: 'disabled',
        });
      }
    }
  }
}

async function captureHiring(page: Page, panel: Locator, state: string) {
  const directory = join(process.env.JOB_RESULTS_DIR ?? 'test-results', process.env.PW_HIRING_CAPTURE_DIR ?? 'hiring');
  mkdirSync(directory, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await panel.evaluate(element => element.scrollIntoView({ block: 'start' }));
      expect(await panel.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await page.screenshot({ path: join(directory, `${state}-${width}-${theme}.png`), animations: 'disabled' });
      if (width === 390) {
        const last = state !== 'candidates' ? panel.getByRole('group', { name: /^6\./ }) : panel.getByRole('radio').last();
        await last.evaluate(element => element.scrollIntoView({ block: 'center' }));
        await page.screenshot({ path: join(directory, `${state}-${width}-${theme}-continued.png`), animations: 'disabled' });
      }
    }
  }
  await page.setViewportSize({ width: 1440, height: 960 });
  await setTheme(page, 'light');
}

async function withTrialProvider(run: () => Promise<void>): Promise<number> {
  let calls = 0;
  const server = createServer(async (request, response) => {
    calls++;
    const chunks: Buffer[] = [];
    for await (const chunk of request) chunks.push(Buffer.from(chunk));
    const input = JSON.parse(Buffer.concat(chunks).toString());
    if (request.url !== '/responses' || request.headers.authorization || input.tools.length || input.store) {
      response.writeHead(400).end();
      return;
    }
    response.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
      model: input.model, status: 'completed', usage: { input_tokens: 300, output_tokens: 100 },
      output: [{ type: 'message', content: [{ type: 'output_text', text: 'Sample report: release evidence is incomplete.' }] }],
    }));
  });
  try {
    await new Promise<void>((resolve, reject) => {
      server.once('error', reject);
      server.listen(Number(process.env.PW_E2E_HIRING_PROVIDER_PORT), '127.0.0.1', resolve);
    });
    await run();
    return calls;
  } finally {
    await new Promise<void>(resolve => server.close(() => resolve()));
  }
}

test.describe.configure({ retries: 0 });

test('the owner checks and publishes a project team and sees both members of a hierarchy cycle', async ({ page }) => {
  test.skip(process.env.PW_E2E_PROFILE !== 'team-editor', 'Requires the isolated networked demo profile.');
  test.setTimeout(210_000);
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

  async function activate(roleId: string, displayName: string | undefined, recoveryIndex: number, place: { kind: string; id: string }) {
    const path = `/api/workspaces/${workspace.id}/team-members/instances`;
    const data = { roleId, displayName, place };
    const verified = await page.request.post('/api/auth/step-up', {
      headers, data: { code: recoveryCodes[recoveryIndex], purpose: purposeOf('team-member.change', path, data) },
    });
    expect(verified.ok(), await verified.text()).toBe(true);
    return json<CreatedMember>(await page.request.post(path, { headers, data }));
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
    rights: [{ decisionKind: 'team-member.report.publish', holder: cost.handle, right: 'upward-only', team: scope }],
  };
  const initialVersion = await json<TeamPublication>(await page.request.post(projectRoute + '/publish', {
    headers, data: { baseVersion: null, definition: initial },
  }));

  await page.setViewportSize({ width: 1440, height: 960 });
  await page.goto(`/#/workspace/team?workspace=${encodeURIComponent(workspace.id)}`);
  await openManaged(page, 'Edit the team of Demo App', 'Demo App');
  const surface = page.getByTestId('team-editor');
  // The demo workspace is seeded with a Quality lead that has no profile yet; the Team page asks for it.
  const unprovisionedProjectReads = new Set<string>([new URL(
    `/api/workspaces/${workspace.id}/team-members/instances/quality-lead-demo-app/profile`, page.url()).href]);
  page.on('console', message => {
    // The first attempt of a protected change is refused, and the dialog then names that change.
    const expectedStepUp = /\/(team-templates\/place|hiring\/hire)$/.test(message.location().url)
      && message.text().includes('403 (Forbidden)');
    const expectedMissing = unprovisionedProjectReads.has(message.location().url)
      && message.text().includes('404 (Not Found)');
    if (message.type() === 'error' && !expectedStepUp && !expectedMissing) {
      errors.push(`${message.text()} ${message.location().url}`);
    }
  });
  const currentVersion = surface.getByTestId('active-team-version');
  expect(await readStudioHint(currentVersion)).toBe(initialVersion.version);
  await saveTemplate(surface, 1);
  await dragConnection(page, cost.instanceId, lead.instanceId);
  const rights = surface.getByTestId('team-member-inspector');
  await rights.getByLabel('Decision kind').selectOption('team.hire');
  await expect(rights.getByRole('checkbox', { name: 'Grant to team top' })).toBeDisabled();
  await rights.getByLabel('Decision kind').selectOption('team-member.report.publish');
  await rights.getByRole('combobox', { name: 'Decision right', exact: true }).selectOption('with-second-opinion');
  await surface.getByTestId(`team-node-${lead.instanceId}`).click();
  await expect(rights.getByRole('heading', { name: 'Rowan Bell' })).toBeVisible();
  await rights.getByLabel('Decision kind').selectOption('team.hire');
  await rights.getByRole('checkbox', { name: 'Grant to team top' }).check();
  mkdirSync(screenshots, { recursive: true });
  await rights.screenshot({ path: join(screenshots, 'team-top-hiring-grant.png'), animations: 'disabled' });
  await surface.getByLabel('Weekly team budget (USD)').fill('10');
  await expect(surface.getByText('Unpublished draft')).toBeVisible();
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(surface.getByRole('region', { name: 'Draft check' })).toContainText('No errors or warnings');
  await surface.getByRole('button', { name: 'Publish', exact: true }).click();
  // AGT-4977: the draft's consequences, with the team's weekly cost before and after, come before publishing.
  const consequences = surface.getByTestId('change-preview');
  await expect(consequences.getByTestId('change-weekly-cost')).toBeVisible();
  await consequences.screenshot({ path: join(screenshots, 'team-publish-consequences.png'), animations: 'disabled' });
  await consequences.getByTestId('change-preview-confirm').click();
  await expect(surface.getByText('Version published')).toBeVisible();
  const version = await readStudioHint(currentVersion);
  expect(version).not.toBe(initialVersion.version);
  const read = await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers }));
  expect(read.version).toBe(version);
  expect(read.definition.rights).toContainEqual({ decisionKind: 'team-member.report.publish', right: 'with-second-opinion',
    holder: cost.handle, team: scope });
  expect(read.definition.rights).toContainEqual({ decisionKind: 'team.hire', right: 'alone', holder: lead.handle, team: scope });
  expect(read.definition.weeklyBudgetUsd).toBe(10);
  const communication = surface.getByRole('checkbox', { name: 'Communication', exact: true });
  await communication.click();
  await expect(communication).not.toBeChecked();
  await communication.click();
  await saveTemplate(surface, 2);
  await surface.getByTestId(`team-node-${cost.instanceId}`).click();
  await capture(page, surface, cost.instanceId);

  await page.setViewportSize({ width: 1440, height: 960 });
  await dragConnection(page, lead.instanceId, cost.instanceId);
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(surface.getByRole('region', { name: 'Draft check' })).toContainText('Fix errors before publishing');
  await expect(surface.getByTestId(`team-node-${cost.instanceId}`)).toContainText('1 error');
  await expect(surface.getByTestId(`team-node-${lead.instanceId}`)).toContainText('2 issues');
  await expect(surface.getByRole('region', { name: 'Draft check' })).toContainText('Only the team top can hold a team hiring or editing grant.');
  await expect(surface.getByRole('button', { name: 'Publish', exact: true })).toBeDisabled();
  expect((await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers }))).version).toBe(version);

  await surface.getByRole('button', { name: 'Team', exact: true }).click();
  await openManaged(page, 'Edit the team of the workspace');
  expect(await readStudioHint(currentVersion)).toBe(workspaceVersion.version);
  await surface.getByRole('button', { name: 'Add team member' }).click();
  await surface.getByRole('button', { name: 'Add an existing member' }).click();
  await surface.getByLabel('Existing team member').selectOption(cost.instanceId);
  await surface.getByRole('button', { name: 'Add to draft' }).click();
  await expect(surface.getByTestId(`team-node-${cost.instanceId}`)).toBeVisible();
  await surface.getByRole('button', { name: 'Remove team member' }).click();
  await expect(surface.getByTestId(`team-node-${cost.instanceId}`)).toHaveCount(0);
  await surface.getByRole('button', { name: 'Add team member' }).click();
  const hiring = surface.getByTestId('hiring');
  await hiring.getByLabel('Charter focus').fill('Make release notes easier to verify');
  await hiring.getByLabel('Agent role').selectOption('performance-engineer');
  await expect(hiring.getByLabel('Agent role').locator('option:checked')).toHaveText('Performance engineer');
  await captureHiring(page, hiring, 'performance-engineer');
  await hiring.getByLabel('Agent role').selectOption('documentation-editor');
  await expect(hiring.getByLabel('Place')).toHaveValue(workspace.id);
  await hiring.getByLabel('Autonomy').selectOption('A1');
  await hiring.getByLabel('Days between reports').fill('3');
  await hiring.getByLabel('Weekly budget (USD)').fill('2');
  await hiring.getByLabel('Reports to').selectOption(lead.instanceId);
  await hiring.getByLabel('Charter limits').fill('Never move a card or change its status.');
  await captureHiring(page, hiring, 'questions');
  await hiring.getByRole('button', { name: 'Find candidates' }).click();
  await expect(hiring.getByRole('radio')).toHaveCount(3);
  await hiring.getByRole('radio', { name: /^Lean/i }).check();
  await captureHiring(page, hiring, 'candidates');
  await hiring.getByRole('button', { name: 'Review trial cost' }).click();
  await expect(hiring.getByRole('region', { name: 'Trial task' })).toContainText('Estimated cost');
  const providerCalls = await withTrialProvider(async () => {
    await hiring.getByRole('button', { name: 'Run trial task' }).click();
    await expect(hiring.getByRole('region', { name: 'Trial task' })).toContainText('Sample report: release evidence is incomplete.');
  });
  expect(providerCalls).toBe(1);
  const hire = hiring.getByRole('button', { name: /^Hire / });
  const hireName = (await hire.innerText()).replace(/^Hire /, '');
  await hire.click();
  await expect(hiring.getByTestId('change-cost-after')).toBeVisible();
  await hiring.getByTestId('change-preview-confirm').click();
  await confirmStepUp(hiring, recoveryCodes[3], `You confirm: hire ${hireName}`);
  await hiring.getByTestId('change-preview-confirm').click();
  const inspector = surface.getByTestId('team-member-inspector');
  await expect(inspector.getByRole('heading', { name: hireName, exact: true })).toBeVisible();
  await expect(inspector.getByText('Documentation editor', { exact: true })).toBeVisible();
  await expect(surface.getByRole('status').filter({ hasText: 'started in Shadow' })).toContainText('Draft goal');
  const afterHire = await json<TeamEditorState>(await page.request.post(workspaceRoute + '/load', { headers }));
  const member = afterHire.members.find(row => row.name === hireName && row.place?.id === workspace.id)!;
  expect(member.state).toBe('shadow');
  expect(afterHire.definition.relations).toContainEqual(expect.objectContaining({ kind: 'reports-to', from: member.id, to: lead.instanceId }));
  const listedGoals = await json<{ items: { title: string; state: string; owner: string }[] }>(
    await page.request.get(`/api/projects/${project.id}/goals`));
  expect(listedGoals.items).toContainEqual(expect.objectContaining({
    title: 'Make release notes easier to verify', state: 'draft', owner: member.handle,
  }));
  // Remove the demonstration-only workspace role from the project draft before placing it elsewhere.
  await surface.getByRole('button', { name: 'Team', exact: true }).click();
  await openManaged(page, 'Edit the team of Demo App', 'Demo App');
  await surface.getByTestId(`team-node-${lead.instanceId}`).click();
  await surface.getByRole('button', { name: 'Remove team member' }).click();
  await saveTemplate(surface, 3);

  const destination = workspace.projects.find(item => item.displayName === 'Demo Platform')!;
  const destinationRoute = `/api/projects/${destination.id}/team`;
  await surface.getByRole('button', { name: 'Team', exact: true }).click();
  await openManaged(page, 'Edit the team of Demo Platform', 'Demo Platform');
  await surface.getByRole('button', { name: 'Load from catalog', exact: true }).click();
  await surface.getByRole('combobox', { name: 'Template version', exact: true }).selectOption({ label: 'Delivery team · v3' });
  await surface.getByRole('button', { name: 'Load draft' }).click();
  await expect(surface.getByText('Loaded Delivery team · v3 as a draft.')).toBeVisible();
  await expect(surface.getByTestId('active-team-version')).toHaveText('No active version');
  await expect(inspector.getByRole('heading', { name: 'Quinn', exact: true })).toBeVisible();
  expect((await json<TeamEditorState>(await page.request.post(destinationRoute + '/load', { headers }))).members
    .filter(member => member.place?.id === destination.id)).toHaveLength(0);

  await surface.getByRole('button', { name: 'Team', exact: true }).click();
  await openManaged(page, 'Templates');
  const catalog = page.getByTestId('team-template-catalog');
  await expect(catalog.getByRole('heading', { name: 'Delivery team · v3' })).toBeVisible();
  for (const team of ['Software product team', 'Website team', 'Operations and hosting team', 'Research and concept team']) {
    await expect(catalog.getByRole('button', { name: `${team} v1 · Shipped`, exact: true })).toBeVisible();
  }
  await catalog.getByRole('button', { name: 'Software product team v1 · Shipped', exact: true }).click();
  const starterDetails = catalog.getByRole('region', { name: 'Selected template' });
  await expect(starterDetails).toContainText('One Developer implements cards across Angular and .NET');
  await capturePanel(page, starterDetails, 'shipped-template-details');
  await catalog.getByRole('button', { name: 'Delivery team v1', exact: true }).click();
  await catalog.getByLabel('Compare with').selectOption({ label: 'Delivery team · v2' });
  await catalog.getByRole('button', { name: 'Compare', exact: true }).click();
  const comparison = catalog.getByRole('region', { name: 'Comparison results' });
  await expect(comparison).toContainText('Added');
  await expect(comparison).toContainText('Changed');
  await expect(comparison).toContainText('Upward only');
  await expect(comparison).toContainText('With second opinion');

  await catalog.getByRole('button', { name: 'Delivery team v3', exact: true }).click();
  await catalog.getByLabel('Destination').selectOption(destination.id);
  await catalog.getByRole('button', { name: 'Place team', exact: true }).click();
  await confirmStepUp(catalog, recoveryCodes[4], 'You confirm: place the team Delivery team in Demo Platform.');
  await catalog.getByRole('button', { name: 'Place team', exact: true }).click();
  await expect(catalog.getByRole('status').filter({ hasText: 'Published team version 1 in Demo Platform.' })).toBeVisible();
  const placed = await json<TeamEditorState>(await page.request.post(destinationRoute + '/load', { headers }));
  expect(placed.version).toMatch(/^[a-f0-9]{40}$/);
  expect(placed.definition.members).toHaveLength(2);
  const placedMembers = placed.definition.members.map(id => placed.members.find(member => member.id === id));
  expect(placedMembers.map(member => [member?.roleId, member?.name])).toEqual([
    ['cost-controller', 'Quinn'], ['documentation-editor', 'Avery'],
  ]);
  await expect(catalog.getByRole('button', { name: 'Demo Platform', exact: true })).toBeVisible();
  await catalog.getByLabel('Compare with').selectOption({ label: 'Demo Platform' });
  await catalog.getByRole('button', { name: 'Compare', exact: true }).click();
  await expect(comparison).toContainText('No differences in members, relations or rights.');
  await catalog.getByLabel('Compare with').selectOption({ label: 'Delivery team · v1' });
  await catalog.getByRole('button', { name: 'Compare', exact: true }).click();
  await expect(comparison).toContainText('Upward only');
  await captureCatalog(page, catalog);
  await catalog.getByRole('button', { name: 'Open placed team' }).click();
  expect(await readStudioHint(currentVersion)).toBe(placed.version!);

  // AGT-4985: the project team picks V3; only members added afterwards get an alliterating name.
  await surface.getByRole('button', { name: 'Team', exact: true }).click();
  await openManaged(page, 'Edit the team of Demo App', 'Demo App');
  const naming = surface.getByTestId('team-naming-strategy');
  await expect(naming).toHaveValue('default');
  await expect(naming.locator('option[value="default"]')).toHaveText('Installation default (V2 · Neutral first names)');
  await naming.selectOption('V3');
  await capturePanel(page, surface.getByTestId('team-naming'), 'team-naming-v3');
  await naming.selectOption('V5');
  await surface.getByLabel('Team names, one per line').fill('Cypress\nKestrel');
  await surface.getByLabel('Team names, one per line').blur();
  await capturePanel(page, surface.getByTestId('team-naming'), 'team-naming-v5');
  await naming.selectOption('V3');
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(surface.getByRole('region', { name: 'Draft check' })).toContainText('No errors or warnings');
  await surface.getByRole('button', { name: 'Publish', exact: true }).click();
  await expect(surface.getByTestId('team-naming-preview')).toContainText('existing names stay');
  await surface.getByTestId('change-preview-confirm').click();
  await expect(surface.getByText('Version published')).toBeVisible();
  const named = await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers }));
  expect(named.definition.namingStrategy).toBe('V3');
  const added = await activate('developer', undefined, 6, place);
  const addedName = (await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers })))
    .members.find(row => row.id === added.instanceId)!.name;
  // V3: a neutral given name with the initial of the Agent role (Developer).
  expect(addedName).toMatch(/^D/);
  const kept = (await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers })))
    .members.find(row => row.id === cost.instanceId)!;
  expect(kept.name).toBe('Avery Chen');

  // The demo workspace is seeded with one Quality lead in Demo App, the most this role allows per place.
  const quality = named.members.find(row => row.id === 'quality-lead-demo-app')!;
  const design = await activate('design-lead', 'Sasha Reed', 8, place);
  const withDesign = await json<TeamPublication>(await page.request.post(projectRoute + '/publish', { headers, data: {
    baseVersion: named.version,
    definition: {
      ...named.definition,
      members: [...named.definition.members, design.instanceId, quality.id],
      relations: [
        ...named.definition.relations,
        { kind: 'reports-to', from: design.instanceId, to: lead.instanceId },
        { kind: 'reports-to', from: quality.id, to: lead.instanceId },
      ],
    },
  } }));
  await surface.getByRole('button', { name: 'Team', exact: true }).click();
  await openManaged(page, 'Edit the team of Demo App', 'Demo App');
  expect(await readStudioHint(currentVersion)).toBe(withDesign.version);
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  const draftCheck = surface.getByRole('region', { name: 'Draft check' });
  const addDesignRights = draftCheck.getByTestId('add-design-rights');
  await expect(draftCheck).toContainText('Sasha Reed (design lead) has no rights for design decisions yet.');
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    expect(await draftCheck.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
    await capturePanel(page, draftCheck, `design-rights-warning-${width}`);
  }
  await addDesignRights.click();
  await expect(surface.getByText('Unpublished draft')).toBeVisible();
  await expect(inspector.getByRole('heading', { name: 'Sasha Reed' })).toBeVisible();
  const designKinds = ['design.rule.change', 'design.review.ui'];
  for (const kind of designKinds) {
    await inspector.getByLabel('Decision kind').selectOption(kind);
    await expect(inspector.getByRole('combobox', { name: 'Decision right', exact: true })).toHaveValue('alone');
  }
  await capturePanel(page, inspector, 'design-rights-draft-390');
  await page.setViewportSize({ width: 1440, height: 960 });
  await capturePanel(page, inspector, 'design-rights-draft-1440');
  expect(await readStudioHint(currentVersion)).toBe(withDesign.version);
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(draftCheck).toContainText('No errors or warnings');
  await surface.getByRole('button', { name: 'Publish', exact: true }).click();
  await surface.getByTestId('change-preview-confirm').click();
  await expect(surface.getByText('Version published')).toBeVisible();
  const designTeam = await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers }));
  for (const decisionKind of designKinds) {
    expect(designTeam.definition.rights).toContainEqual({ decisionKind, right: 'alone', holder: design.handle, team: scope });
  }
  expect(designTeam.definition.relations).toContainEqual(expect.objectContaining({
    kind: 'second-opinion-for', from: quality.id, to: design.instanceId,
  }));

  // AGT-5472: the Owner lets two members accept held cards, keeps research cards and sees the new authority first.
  await surface.getByTestId(`team-node-${lead.instanceId}`).click();
  await inspector.getByLabel('Decision kind').selectOption('card.acceptance');
  await inspector.getByRole('combobox', { name: 'Decision right', exact: true }).selectOption('with-second-opinion');
  const acceptance = inspector.getByTestId('team-acceptance');
  await expect(acceptance.getByRole('radio', { name: 'Advise only' })).toBeChecked();
  const missingOpinion = acceptance.getByTestId('team-acceptance-missing');
  await expect(missingOpinion).toContainText('No one gives a second opinion for Rowan Bell');
  await captureAcceptance(page, surface, acceptance, 'acceptance-missing-opinion');
  await missingOpinion.getByLabel('Second opinion from').selectOption(design.instanceId);
  await missingOpinion.getByRole('button', { name: 'Add second opinion' }).click();
  await acceptance.getByRole('radio', { name: 'Accept or send back when both agree' }).check();
  await acceptance.getByRole('checkbox', { name: 'Research', exact: true }).check();
  await expect(acceptance.getByTestId('team-acceptance-effect')).toHaveText(
    'Rowan Bell decides, Sasha Reed gives an independent second opinion. If they disagree, the card stays with you.');
  await captureAcceptance(page, surface, acceptance, 'acceptance-act');
  await surface.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(draftCheck).toContainText('No errors or warnings');
  await surface.getByRole('button', { name: 'Publish', exact: true }).click();
  const authority = surface.getByTestId('team-authority-change');
  await expect(authority).toContainText('Change of authority');
  await expect(authority).toContainText('Rowan Bell and Sasha Reed can accept held cards or send them back when both agree');
  await expect(surface.getByTestId('change-preview-confirm')).toBeEnabled();
  await captureAcceptance(page, surface, authority, 'acceptance-publish');
  await surface.getByTestId('change-preview-confirm').click();
  await expect(surface.getByText('Version published')).toBeVisible();
  const accepting = await json<TeamEditorState>(await page.request.post(projectRoute + '/load', { headers }));
  expect(accepting.definition.rights).toContainEqual({ decisionKind: 'card.acceptance', right: 'with-second-opinion',
    holder: lead.handle, team: scope, mode: 'act', ownerKeptCardKinds: ['research'] });
  expect(accepting.definition.relations).toContainEqual(expect.objectContaining({
    kind: 'second-opinion-for', from: design.instanceId, to: lead.instanceId,
  }));
  expect(errors).toEqual([]);

  await page.setViewportSize({ width: 1440, height: 960 });
  // Projects are added in Settings > Workspaces (AGT-5388: the Projects page tree is gone).
  const management = await openWorkspaceManagement(page);
  // The disposable stack has no coding hosts. No checkout or coding run is requested.
  await page.route('**/api/projects/execution-capability', route => route.fulfill({ json: { localCodingAdmitted: true } }));
  await management.locator(`[data-testid="settings-workspace-row"][data-workspace-id="${workspace.id}"]`)
    .getByTestId('settings-workspace-add-project').click();
  const dialog = page.getByTestId('onboard-project-dialog');
  await dialog.getByTestId('onboard-project-more').click();
  const starter = dialog.getByTestId('onboard-project-starter-team');
  await expect(starter).toHaveValue('');
  await starter.selectOption({ label: 'Website team · v1 · Shipped' });
  await expect(dialog).toContainText('Build and maintain a public website.');
  await dialog.getByTestId('onboard-project-display-name').fill('Starter website');
  await dialog.getByTestId('onboard-project-short-code').fill('SITE');
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await starter.scrollIntoViewIfNeeded();
      expect(await dialog.evaluate(el => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
      await dialog.screenshot({ path: join(screenshots, `starter-onboarding-${width}-${theme}.png`), animations: 'disabled' });
    }
  }

  const create = page.waitForResponse(response => response.request().method() === 'POST'
    && new URL(response.url()).pathname === '/api/v1/projects' && response.ok()).then(async response => {
    const created = await response.json() as { id: string };
    // The demo stack registers the project without a checkout, execution placement or management policy.
    for (const path of [
      '/api/projects/Starter%20website/pipeline-definition',
      '/api/projects/Starter%20website/checkout/status',
      '/api/v1/management/retention/policy',
      `/api/v1/projects/${created.id}/placement`,
    ]) unprovisionedProjectReads.add(new URL(path, response.url()).href);
    return created;
  });
  const placements: { projectId: string; placementId: string }[] = [];
  await page.route('**/team-templates/place', route => {
    placements.push(route.request().postDataJSON());
    return route.continue();
  });
  await dialog.getByTestId('onboard-project-submit').click();
  const created = await create;
  await expect(dialog.getByTestId('onboard-project-step-team')).toContainText('Verify to place');
  const factor = dialog.getByLabel('Authenticator or recovery code');
  await expect(factor).toBeVisible();
  await expect(dialog.getByTestId('step-up-action')).toContainText('in Starter website.');
  await capturePanel(page, dialog, 'starter-placement-step-up-390');
  const starterRoute = `/api/projects/${created.id}/team/load`;
  expect((await json<TeamEditorState>(await page.request.post(starterRoute, { headers }))).version).toBeNull();
  await factor.fill(recoveryCodes[7]);
  await dialog.getByRole('button', { name: 'Verify code' }).click();
  await expect(dialog.getByTestId('onboard-project-step-team')).toHaveAttribute('data-state', 'done');
  await dialog.getByTestId('onboard-project-open-settings').click();
  await expect(dialog).toBeHidden();
  expect(placements.map(placement => placement.projectId)).toEqual([created.id, created.id]);
  expect(placements[0].placementId).toBe(placements[1].placementId);
  const website = await json<TeamEditorState>(await page.request.post(starterRoute, { headers }));
  expect(website.version).toMatch(/^[a-f0-9]{40}$/);
  expect(website.definition.members.map(id => website.members.find(member => member.id === id)?.roleId)).toEqual([
    'product-manager', 'developer', 'design-lead', 'documentation-editor', 'deployment-hosting',
  ]);
  expect(errors).toEqual([]);
});

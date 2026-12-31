import { test, expect, type Locator, type Page } from '@playwright/test';
import { join } from 'node:path';
import { setSettledTheme, sampleColours } from '../helpers/theme';
import { contrastRatio } from '../helpers/contrast';

async function capture(page: Page, view: string, stage = 'after', target?: Locator) {
  const panel = page.locator('#workspace-settings-panel');
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 960 });
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      if (view === 'standards') {
        await page.getByRole('region', { name: 'Cards at once project values' }).evaluate(node => {
          const container = node.closest('[data-testid="settings-content"]')!;
          container.scrollTop += node.getBoundingClientRect().bottom - container.getBoundingClientRect().bottom + 38;
        });
      }
      if (view === 'draft') {
        await expect(page.getByRole('group', { name: 'Draft changes' })).toBeInViewport({ ratio: 1 });
        await expect(page.getByTestId('settings-preview')).toBeEnabled();
        const draftBar = await page.getByRole('group', { name: 'Draft changes' }).boundingBox();
        const body = await page.getByTestId('settings-content').boundingBox();
        expect(body!.y + body!.height).toBeLessThanOrEqual(draftBar!.y + 1);
      }
      const selectors: Record<string, string[]> = {
        'batch-editor': ['#batch-options'],
        'batch-overview': ['[data-testid="own-value"][aria-label^="Mercury, Batches"]'],
        'batch-values': ['[data-testid="own-values"]'],
        'batch-preview': ['[data-testid="settings-impact"]'],
        draft: ['[data-testid="settings-discard"]', '[data-testid="settings-preview"]', '[data-testid="setting-unsaved"]'],
        settings: ['[data-testid="settings-baseline"]', '[data-testid="project-values"]', '[data-testid="own-value"]'],
        standards: ['label[for="standard-maxParallelism"]', '[data-testid="hint-maxParallelism"]', '[data-testid="own-values"] a'],
        preview: ['[data-testid="settings-save"]', '[data-testid="all-projects-title"]', '[data-testid="impact-project"]', '[data-testid="owner-needed"]'],
        changes: ['[data-testid="change-author"]', '[data-testid="history-edits"]'],
      };
      for (const selector of selectors[view] ?? []) {
        const sample = await sampleColours(page, '#workspace-settings-panel ' + selector);
        expect(contrastRatio(sample.color, sample.bg), view + ' ' + theme + ' ' + selector).toBeGreaterThanOrEqual(4.5);
      }
      const scrollArea = view === 'models' ? panel : page.getByTestId('settings-content');
      expect(await scrollArea.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      const overflow = await panel.evaluate(node => ({
        panel: node.scrollWidth - node.clientWidth,
        page: document.documentElement.scrollWidth - document.documentElement.clientWidth,
        offenders: Array.from(node.querySelectorAll<HTMLElement>('*'))
          .filter(item => item.scrollWidth > item.clientWidth + 1 && getComputedStyle(item).overflowX === 'visible')
          .slice(0, 12).map(item => item.tagName + ' ' + item.getAttribute('class') + ' ' + item.scrollWidth),
      }));
      expect(overflow.panel, view + ' ' + theme + ' ' + width + ' ' + overflow.offenders.join(', ')).toBeLessThanOrEqual(1);
      expect(overflow.page).toBeLessThanOrEqual(1);
      if (target) await target.evaluate(node => node.scrollIntoView({ block: 'center' }));
      if (process.env.JOB_RESULTS_DIR) await page.screenshot({path: join(process.env.JOB_RESULTS_DIR, view, stage + '-' + width + '-' + theme + '.png'), animations:'disabled'});
    }
  }
  await page.setViewportSize({ width: 1440, height: 960 });
}

async function open(page: Page, refusal?: number) {
  const names = ['Atlas', 'Harbour', 'Mercury', 'Beacon', 'Waypoint', 'Cedar'];
  const projects = names.map((displayName, index) => ({
    storageLocation: '/' + displayName, repositoryPath: null, displayName, name: displayName, id: 'p' + index, projectId: 'p' + index,
    workspaceId: index < 3 ? 'product' : 'tools', shortCode: displayName.slice(0, 3).toUpperCase(),
  }));
  const workspaces = ['Product', 'Tools'].map((displayName, index) => {
    const id = index ? 'tools' : 'product';
    return { displayName, name: displayName, id, workspaceId: id, projects: projects.filter(project => project.workspaceId === id) };
  });
  await page.route('**/api/v1/workspaces*', route => route.fulfill({ json: workspaces }));
  await page.route('**/api/v1/projects', route => route.fulfill({ json: projects }));
  await page.route('**/api/watch-paths*', route => route.fulfill({ json: [] }));
  // The shell reads context for the synthetic project directory on startup.
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: {
    milestones: [], days: [], summary: { unreadCount: 0, openCourseCorrections: [], autonomyShare: null,
      teamMemberDecisions: 0, ownerDecisions: 0, codeChangeByArea: [] },
  } }));
  await page.route('**/api/projects/*/goals', route => route.fulfill({ json: { items: [], invalid: [], count: 0 } }));
  await page.route('**/api/workspaces/*/settings', route => route.fulfill({ json: {} }));
  await page.route('**/api/workspaces/*/quota/admission', route => route.fulfill({ json: {
    workspaceId: 'product', workspace: { status: 'ok', codingAllowed: true, hostingAllowed: true }, projects: [],
  } }));
  const row = (id: string, standard: unknown, values: Record<string, unknown> = {}) => ({
    id, standard, builtIn: standard, following: names.length - Object.keys(values).length,
    type: typeof standard === 'number' ? 'integer' : typeof standard,
    own: Object.entries(values).map(([project, value]) => ({ project, value })),
    ownerOnly: id === 'maxParallelism', secondFactor: id === 'maxParallelism',
  });
  const limit = row('maxParallelism', 2, { Mercury: 4, Beacon: 1 });
  const settings = [
    row('briefCheck', true), row('pickupMode', 'auto', { Harbour: 'manual' }),
    row('executionLocation', 'local', { Atlas: 'linux' }), limit,
    row('testing', 'balanced', { Atlas: 'strict', Waypoint: 'fast' }),
    row('batchGate', { enabled: true, maximumSize: 8 }, { Mercury: { enabled: true, maximumSize: 6 } }),
    row('acceptanceRailMayAccept', false, { Harbour: true }),
    row('deployClass', 'K2', { Beacon: 'K3' }), row('causeBreakerEnabled', true, { Waypoint: false }),
  ];
  let version = 21;
  let history: unknown[] = [];
  let refuse = refusal;
  const requests: string[] = [];
  await page.route('**/api/settings/**', async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.slice('/api/settings/'.length);
    const method = request.method();
    requests.push(method + ' ' + path);
    if (method === 'GET') return route.fulfill({ json: { version, settings: path === 'changes' ? history : settings } });
    const body = request.postDataJSON();
    if (path === 'preview' && body.changes.batchGate) {
      const changes = [{ id: 'batchGate', projects: [
        { project: 'Atlas', oldValue: { enabled: true, maximumSize: 8 }, newValue: body.changes.batchGate },
      ] }];
      return route.fulfill({ json: { changes, version, saved: false } });
    }
    const reverting = path === 'changes/first/revert';
    const oldValue = limit.standard;
    const newValue = reverting ? 2 : body.changes.maxParallelism;
    const changes = [{ id: limit.id, ownerOnly: true, secondFactor: true, projects:
      ['Atlas', 'Harbour', 'Waypoint', 'Cedar'].map(project => ({ project, oldValue, newValue })) }];
    if (path === 'preview') return route.fulfill({ json: { changes, version, saved: false } });
    expect(body.version).toBe(version);
    if (refuse) {
      const status = refuse;
      refuse = undefined;
      if (status === 409) {
        version++;
        limit.standard = 3;
      }
      return route.fulfill({ status, json: {} });
    }
    expect(reverting || (path === 'standards' && method === 'PUT')).toBeTruthy();
    limit.standard = newValue;
    version++;
    history = [{ id: reverting ? 'second' : 'first', atUtc: '2026-12-30T09:30:00Z', actor: 'Rhea',
      changes: [{ id: limit.id, oldValue, newValue }], reverts: reverting ? 'first' : null }, ...history];
    await route.fulfill({ json: { changes, version, saved: true } });
  });
  await page.setViewportSize({ width: 1440, height: 960 });
  await page.goto('/#/settings');
  await expect(page.getByTestId('error-dialog-overlay')).toBeHidden();
  await expect(page.getByRole('button', { name: 'Mercury', exact: true })).toBeVisible({ timeout: 20000 });
  return requests;
}

async function edit(page: Page, captureDraft = false) {
  await page.getByTestId('workspace-settings-rail-standards').click();
  await page.getByRole('spinbutton', { name: 'Cards at once' }).fill('5');
  await expect(page.getByText('Not saved', { exact: true })).toBeVisible();
  await expect(page.getByRole('group', { name: 'Draft changes' })).toBeInViewport({ ratio: 1 });
  if (captureDraft) await capture(page, 'draft');
  await page.getByTestId('settings-preview').press('Enter');
  await expect(page.getByText('4 projects change')).toBeVisible();
  await expect(page.getByText('Owner required', {exact: true})).toBeVisible();
  await expect(page.getByText('Second factor required', {exact: true})).toBeVisible();
}

function watchErrors(page: Page) {
  const errors: string[] = [];
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.location().url + ' ' + message.text());
  });
  page.on('pageerror', error => errors.push(error.message));
  page.on('requestfailed', request => {
    if (request.failure()?.errorText !== 'net::ERR_ABORTED') errors.push(request.url());
  });
  return errors;
}

test('discard restores the saved batch options after invalid JSON', async ({ page }) => {
  const errors = watchErrors(page);
  const requests = await open(page);
  await page.getByTestId('workspace-settings-rail-standards').click();
  const options = page.getByRole('textbox', { name: 'Batch options', exact: true });
  const saved = await options.inputValue();
  await options.fill('{');
  await options.blur();
  await expect(options).toHaveAttribute('aria-invalid', 'true');
  await expect(page.getByTestId('settings-preview')).toBeDisabled();
  await page.getByTestId('settings-discard').click();
  await expect(page.getByRole('group', { name: 'Draft changes' })).toBeHidden();
  await expect(options).toHaveValue(saved);
  await expect(options).toHaveAttribute('aria-invalid', 'false');
  await capture(page, 'batch-editor', 'after', options);
  expect(requests).toEqual(['GET standards', 'GET standards']);
  expect(errors).toEqual([]);
});

test('shows batch sizes for affected projects and projects keeping their own options', async ({ page }) => {
  const errors = watchErrors(page);
  await open(page);
  const batch = page.getByTestId('own-value').and(page.getByRole('button', { name: /^Mercury, Batches/ }));
  await expect(batch).toHaveText('On · Maximum size 6');
  await capture(page, 'batch-overview', 'after', batch);
  await page.getByTestId('workspace-settings-rail-standards').click();
  await page.getByTestId('standard-count-batchGate').click();
  const own = page.getByTestId('own-values');
  await expect(own).toContainText('Mercury');
  await expect(own).toContainText('On · Maximum size 6');
  await capture(page, 'batch-values', 'after', own);
  await expect(page.getByRole('combobox', { name: 'Batches', exact: true })).toHaveValue('true');
  const options = page.getByRole('textbox', { name: 'Batch options', exact: true });
  await options.fill(JSON.stringify({ enabled: true, maximumSize: 5 }));
  await options.blur();
  await page.getByTestId('settings-preview').click();
  const impact = page.getByTestId('settings-impact');
  await expect(impact.getByTestId('impact-project')).toHaveText('Atlas');
  await expect(impact).toContainText(/Atlas\s*On · Maximum size 8\s*On · Maximum size 5/);
  await expect(page.getByTestId('settings-content')).toContainText('Mercury · On · Maximum size 6');
  await capture(page, 'batch-preview', 'after', impact);
  expect(errors).toEqual([]);
});

test('overview, preview, save and change back', async ({ page }) => {
  const errors = watchErrors(page);
  const requests = await open(page);
  await expect(page.getByText('5 of 6 projects have their own values.')).toBeVisible();
  await capture(page, 'settings');
  await page.getByRole('button', {name:'Mercury, Cards at once, 4', exact: true}).focus();
  await page.keyboard.press('End');
  await page.keyboard.press('Home');
  await expect(page.getByTestId('all-projects-title')).toBeInViewport();
  await page.getByRole('button', { name: 'Mercury', exact: true }).press('Enter');
  await expect(page.getByRole('link', { name: 'Project settings' })).toHaveAttribute('href', '#/projects/mercury/settings');
  const detail = page.getByTestId('project-detail-value').filter({ hasText: /^4$/ });
  await expect(detail).toHaveAccessibleName('Mercury, Cards at once, 4');
  await detail.press('Enter');
  await expect(page.getByRole('spinbutton', { name: 'Cards at once' })).toHaveValue('4');
  await page.getByRole('button', { name: 'Back to overview' }).click();
  expect(requests).toEqual(['GET standards']);
  await page.getByTestId('workspace-settings-rail-standards').click();
  await page.getByTestId('standard-count-maxParallelism').press('Enter');
  await expect(page.getByRole('region', { name: 'Cards at once project values' })).toContainText('Mercury');
  await page.getByRole('region', { name: 'Cards at once project values' }).scrollIntoViewIfNeeded();
  await page.keyboard.press('Tab');
  await capture(page, 'standards');
  await expect(page.getByTestId('own-values').getByRole('link', { name: 'Mercury' })).toBeVisible();
  await edit(page, true);
  await expect(page.getByTestId('settings-standards')).toContainText('Atlas');
  await expect(page.getByTestId('settings-standards')).toContainText('Mercury');
  expect(requests).not.toContain('PUT standards');
  await capture(page, 'preview');
  await page.getByTestId('settings-save').press('Enter');
  await expect(page.getByText('Changes saved.')).toBeVisible();
  await page.getByTestId('workspace-settings-rail-changes').click();
  await expect(page.getByText(/Rhea/)).toBeVisible();
  await capture(page, 'changes');
  await page.getByRole('button', { name: 'Change back' }).press('Enter');
  await expect(page.getByText('5 → 2')).toBeVisible();
  await page.getByTestId('settings-save').press('Enter');
  await expect(page.getByText('Changed back')).toBeVisible();
  expect(requests).toContain('POST changes/first/revert');
  await page.getByTestId('workspace-settings-rail-standards').click();
  await expect(page.getByRole('spinbutton', { name: 'Cards at once' })).toHaveValue('2');
  await page.getByTestId('workspace-settings-rail-models').click();
  await expect(page.getByTestId('workspace-default-agent')).toBeVisible();
  await capture(page, 'models');
  expect(errors).toEqual([]);
});

for (const status of [409, 403]) {
  test('keeps entered values on refusal ' + status, async ({ page }) => {
    const requests = await open(page, status);
    await edit(page);
    await page.getByTestId('settings-save').press('Enter');
    if (status === 409) {
      await expect(page.getByText('3 → 5')).toBeVisible();
      expect(requests.filter(request => request === 'POST preview')).toHaveLength(2);
    } else {
      await expect(page.getByRole('alert')).toContainText('Owner');
    }
    expect(requests.filter(request => request === 'PUT standards')).toHaveLength(1);
    await page.getByRole('button', { name: 'Back', exact: true }).click();
    await expect(page.getByRole('spinbutton', { name: 'Cards at once' })).toHaveValue('5');
  });
}

test('the installed catalogue opens with one read and every standard has a control', async ({ page }) => {
  const calls: string[] = [];
  page.on('request', request => {
    const path = new URL(request.url()).pathname;
    if (path.includes('/settings/') && (path.startsWith('/api/settings/') || path.endsWith('/effective'))) calls.push(path);
  });
  const reply = page.waitForResponse('**/api/settings/standards');
  await page.goto('/#/workspace/settings');
  const response = await reply;
  expect(response.ok()).toBe(true);
  const { settings } = await response.json();
  await expect(page.getByRole('table', { name: 'Project settings' })).toBeVisible();
  expect(calls).toEqual(['/api/settings/standards']);
  await page.getByTestId('workspace-settings-rail-standards').click();
  await expect(page.locator('[id^="standard-"]')).toHaveCount(settings.length);
  for (const row of settings) {
    await expect(page.locator('#standard-' + row.id)).toHaveAccessibleName(/.+/);
  }
  expect(calls.every(path => path === '/api/settings/standards')).toBe(true);
});

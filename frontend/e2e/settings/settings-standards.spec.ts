import { test, expect, type Locator, type Page } from '@playwright/test';
import { join } from 'node:path';
import { setSettledTheme, sampleColours } from '../helpers/theme';
import { contrastRatio } from '../helpers/contrast';

// Every card shares one surface that differs from the page. Only the row with the standards is tinted.
async function checkCards(page: Page, view: string) {
  for (const theme of ['light', 'dark'] as const) {
    await setSettledTheme(page, theme);
    const canvas = (await sampleColours(page, '[data-testid="settings-content"]')).bg;
    const cards = '[data-testid="settings-content"] section';
    const card = (await sampleColours(page, cards)).bg;
    expect(card, view + ' card in ' + theme).not.toBe(canvas);
    for (let index = 0; index < await page.locator(cards).count(); index++) {
      expect((await sampleColours(page, cards, index)).bg).toBe(card);
    }
    if (view !== 'overview') continue;
    expect((await sampleColours(page, '[data-testid="settings-suggestions"]')).bg).toBe(card);
    const cells = '[data-testid="project-comparison"] tr:not([data-testid="settings-baseline"]) :is(th, td)';
    for (let index = 0; index < await page.locator(cells).count(); index++) {
      expect((await sampleColours(page, cells, index)).bg).toBe(card);
    }
    expect((await sampleColours(page, '[data-testid="settings-baseline"] td')).bg).not.toBe(card);
  }
}

// Left edge of the text, without the padding of its element.
async function textLeft(target: Locator) {
  return target.evaluate(node => {
    const range = document.createRange();
    range.selectNodeContents(node);
    return range.getBoundingClientRect().left;
  });
}

async function capture(page: Page, view: string) {
  await page.mouse.move(0, 0);
  const panel = page.getByTestId('settings-content');
  for (const width of [1440, 390]) {
    const height = width === 390 ? 900 : 960;
    await page.setViewportSize({ width, height });
    if (view === 'standards') {
      const extra = await panel.evaluate(node => node.scrollHeight - node.clientHeight);
      await page.setViewportSize({ width, height: height + extra + 8 });
    }
    if (view === 'testing' && width === 390) {
      await page.getByRole('columnheader', { name: /Error stop/ })
        .evaluate(node => node.scrollIntoView({ block: 'nearest', inline: 'end' }));
    }
    if (view === 'batch-draft') {
      await page.getByTestId('standard-count-batchGate-maximumSize').evaluate(node => node.scrollIntoView({ block: 'center' }));
    } else if (view !== 'speech-draft') {
      await panel.evaluate(node => node.scrollTop = 0);
    }
    if (view === 'overview') {
      const suggestion = page.getByRole('button', { name: /Suggested changes/ });
      if (await suggestion.getAttribute('aria-expanded') === 'true') await suggestion.click();
      await page.mouse.move(0, 0);
    }
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      const selectors: Record<string, string[]> = {
        testing: ['[data-testid="settings-baseline"] button', '[data-testid="project-values"]'],
        'speech-search': ['[data-testid="settings-content"] strong'],
        'speech-draft': ['[data-testid="all-projects-title"]', '[data-testid="settings-preview"]'],
        'batch-draft': ['[data-testid="standard-count-batchGate-maximumSize"]', '[data-testid="settings-preview"]'],
        overview: ['[data-testid="settings-baseline"] button', '[data-testid="project-values"]', '[data-testid="own-value"]'],
        standards: ['[data-testid="standard-count-maxParallelism"]', '[data-testid="hint-maxParallelism"]', '[data-testid="own-values"] a'],
        preview: ['[data-testid="settings-save"]', '[data-testid="impact-project"]', '[data-testid="owner-needed"]'],
        changes: ['[data-testid="change-author"]', '[data-testid="history-edits"]'],
        search: ['[data-testid="settings-content"] small', '[data-testid="settings-content"] strong'],
      };
      for (const selector of selectors[view]) {
        const sample = await sampleColours(page, selector);
        expect(contrastRatio(sample.color, sample.bg), view + ' ' + theme + ' ' + selector).toBeGreaterThanOrEqual(4.5);
      }
      const overflow = await panel.evaluate(node => ({
        panel: node.scrollWidth - node.clientWidth,
        page: document.documentElement.scrollWidth - document.documentElement.clientWidth,
      }));
      expect(overflow.panel, view + ' ' + theme + ' ' + width).toBeLessThanOrEqual(1);
      expect(overflow.page).toBeLessThanOrEqual(1);
      if (view === 'standards') {
        expect(await panel.evaluate(node => node.scrollHeight - node.clientHeight)).toBeLessThanOrEqual(1);
        const approval = page.getByRole('combobox', { name: 'Approval before a deploy' });
        const space = await approval.evaluate((select: HTMLSelectElement) => {
          const style = getComputedStyle(select);
          const context = document.createElement('canvas').getContext('2d')!;
          context.font = style.font;
          const text = context.measureText(select.selectedOptions[0].text).width;
          return select.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight) - text;
        });
        expect(space, 'Room for the native select arrow at ' + width).toBeGreaterThanOrEqual(20);
        const track = await sampleColours(page, '#standard-holdAutomatic');
        const surface = await sampleColours(page, '[data-testid="standard-count-holdAutomatic"]');
        expect(contrastRatio(track.bg, surface.bg), 'Off switch in ' + theme).toBeGreaterThanOrEqual(4.5);
      }
      if (process.env.JOB_RESULTS_DIR) {
        const filename = 'after-' + width + '-' + theme + '.png';
        const path = ['testing', 'speech-search', 'speech-draft', 'batch-draft'].includes(view)
          ? join(process.env.JOB_RESULTS_DIR, view, filename)
          : join(process.env.JOB_RESULTS_DIR, view + '-' + filename);
        await page.screenshot({ path, animations: 'disabled' });
      }
    }
  }
  await page.setViewportSize({ width: 1440, height: 960 });
}

async function open(page: Page, refusal?: number, mixedSpeech = false) {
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
    row('executionLocation', 'class:linux', { Atlas: 'local' }), limit,
    row('testing', 'strict', { Atlas: 'strict', Waypoint: 'fast' }),
    row('batchGate', { enabled: true, maximumSize: 8, deadlineMinutes: 15, scope: 'documentation', urgentTags: ['urgent'], closeSize: 4 }, { Mercury: { enabled: true, maximumSize: 6, deadlineMinutes: 15, scope: 'documentation', urgentTags: ['urgent'], closeSize: 4 } }),
    row('acceptanceRailMayAccept', false, { Harbour: true }),
    row('deployClass', 'K2', { Beacon: 'K3' }), row('causeBreakerEnabled', true, { Waypoint: false }),
    row('automaticFailureContinuationsEnabled', true), row('maxDeliveredReviewRounds', 4),
    row('betaReleaseBy', 'owner'), row('holdAutomatic', false), row('releaseAfterGreenDeploy', true),
    row('quickChanges', 'off'), row('quickScope', 'interface'), row('autonomyLevel', 2),
    row('waitOnQuotaEnabled', true), row('codingEmergencyLimitSeconds', 3600),
    row('dailyUpdateAloud', !mixedSpeech), row('readMorningRoundAloud', true, mixedSpeech ? { Cedar: false } : {}), row('voiceConversation', false),
    row('crashRecoveryEnabled', true),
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
        { project: 'Atlas', oldValue: settings.find(item => item.id === 'batchGate')!.standard, newValue: body.changes.batchGate },
      ] }];
      return route.fulfill({ json: { changes, version, saved: false } });
    }
    const reverting = path === 'changes/first/revert';
    const oldValue = limit.standard;
    const newValue = reverting ? 2 : body.changes.maxParallelism;
    expect(typeof newValue).toBe('number');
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

async function edit(page: Page) {
  if (await page.getByTestId('workspace-settings-rail-standards').getAttribute('aria-current') !== 'page') {
    await page.getByTestId('workspace-settings-rail-standards').click();
  }
  const limit = page.getByRole('spinbutton', { name: 'Cards at the same time' });
  await limit.clear();
  await expect(page.getByTestId('settings-preview')).toBeDisabled();
  await limit.fill('5');
  await expect(page.getByText('Not saved', { exact: true })).toBeVisible();
  await expect(page.getByRole('group', { name: 'Draft changes' })).toBeInViewport({ ratio: 1 });
  await page.getByTestId('settings-preview').press('Enter');
  await expect(page.getByText('4 projects will run differently.')).toBeVisible();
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

test('overview differences, mixed speech and draft destinations', async ({ page }) => {
  test.setTimeout(120000);
  const errors = watchErrors(page);
  await open(page, undefined, true);
  const testing = page.getByRole('columnheader', { name: /Testing/ });
  const search = page.getByRole('searchbox', { name: 'Find a setting' });
  const draft = page.getByRole('group', { name: 'Draft changes' });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await expect(testing).toContainText('1 of 6');
  await expect(page.getByRole('button', { name: 'Different 5' })).toBeVisible();
  await capture(page, 'testing');
  await search.fill('Read updates aloud');
  await expect(page.getByRole('button', { name: /Read updates aloud/ })).toContainText('Daily update Off · Morning round On');
  await capture(page, 'speech-search');
  await search.press('Escape');
  await page.getByRole('button', { name: 'Cedar', exact: true }).click();
  await page.getByTestId('project-detail-value').and(page.getByRole('button', { name: /Read updates aloud/ })).click();
  await page.getByLabel('Read updates aloud', { exact: true }).click();
  await expect(draft).toContainText('1 change not saved');
  await draft.getByRole('button', { name: 'Read updates aloud' }).click();
  await expect(page.getByRole('button', { name: 'Read updates aloud', expanded: true })).toBeFocused();
  await expect(page.getByTestId('all-projects-title')).toHaveText('Cedar');
  await expect(draft).toContainText('Cedar');
  await capture(page, 'speech-draft');
  await page.getByTestId('settings-discard').click();
  await page.getByTestId('workspace-settings-rail-standards').click();
  await page.getByRole('spinbutton', { name: 'Most cards in one batch' }).fill('6');
  await draft.getByRole('button', { name: 'Most cards in one batch' }).click();
  await expect(page.getByTestId('standard-count-batchGate-maximumSize')).toBeFocused();
  await expect(page.getByTestId('hint-batchGate-maximumSize')).toBeVisible();
  await capture(page, 'batch-draft');
  expect(errors).toEqual([]);
});

test('discard restores the saved batch size after invalid input', async ({ page }) => {
  const errors = watchErrors(page);
  const requests = await open(page);
  await page.getByTestId('workspace-settings-rail-standards').click();
  const options = page.getByRole('spinbutton', { name: 'Most cards in one batch' });
  await options.fill('10');
  await expect(page.getByTestId('settings-preview')).toBeDisabled();
  await page.getByTestId('settings-discard').click();
  await expect(page.getByRole('group', { name: 'Draft changes' })).toBeHidden();
  await expect(options).toHaveValue('8');
  expect(requests).toEqual(['GET standards', 'GET standards']);
  expect(errors).toEqual([]);
});

test('shows batch sizes for affected projects and projects keeping their own options', async ({ page }) => {
  const errors = watchErrors(page);
  await open(page);
  const batch = page.getByTestId('own-value').and(page.getByRole('button', { name: /^Mercury, Test several cards together/ }));
  await expect(batch).toHaveText('On');
  await expect(batch).toHaveAccessibleName(/Maximum size 6/);
  await page.getByTestId('workspace-settings-rail-standards').click();
  await page.getByTestId('standard-count-batchGate').click();
  const own = page.getByTestId('own-values');
  await expect(own).toContainText('Mercury');
  await expect(own).toContainText('On · Maximum size 6');
  await expect(page.getByRole('switch', { name: 'Test several cards together' })).toBeChecked();
  await page.getByRole('spinbutton', { name: 'Most cards in one batch' }).fill('5');
  await page.getByTestId('settings-preview').click();
  const impact = page.getByTestId('settings-impact');
  await expect(impact.getByTestId('impact-project')).toHaveText('Atlas');
  await expect(impact).toContainText(/Atlas\s*On · Maximum size 8\s*On · Maximum size 5/);
  await expect(page.getByTestId('settings-preview-dialog')).toContainText('Mercury · On · Maximum size 6');

  expect(errors).toEqual([]);
});

test('overview, preview, save and change back', async ({ page }) => {
  test.setTimeout(150000);
  const errors = watchErrors(page);
  const requests = await open(page);
  await expect(page.getByText(/5 of 6 projects have own values/)).toBeVisible();
  const suggest = page.getByRole('button', { name: /Suggested changes/ });
  await expect(suggest).toHaveAttribute('aria-expanded', 'false');
  await page.mouse.move(0, 0);
  await checkCards(page, 'overview');
  await suggest.press('Enter');
  await expect(suggest).toHaveAttribute('aria-expanded', 'true');
  await checkCards(page, 'overview');
  const baseline = page.getByTestId('settings-baseline');
  await expect(baseline.getByRole('button', { name: /, Off$/ })).toHaveCSS('font-weight', '400');
  const own = page.getByTestId('own-value').and(page.getByRole('button', { name: /^Harbour, Accept finished/ }));
  await expect(own).toHaveCSS('font-weight', '600');
  const heading = page.getByRole('columnheader', { name: /Auto-accept/ });
  const column = await textLeft(heading.getByRole('button'));
  expect(await textLeft(heading.locator('small'))).toBeCloseTo(column, 0);
  expect(await textLeft(baseline.getByRole('button', { name: /, Off$/ }))).toBeCloseTo(column, 0);
  expect((await own.boundingBox())!.x).toBeCloseTo(column, 0);
  await expect(page.getByRole('columnheader', { name: 'Different' })).toHaveCSS('text-align', 'end');
  await capture(page, 'overview');
  await page.keyboard.press('/');
  const search = page.getByRole('searchbox', { name: 'Find a setting' });
  await expect(search).toBeFocused();
  await search.fill('batch');
  await expect(page.getByText('5 settings for “batch”')).toBeVisible();
  await capture(page, 'search');
  await search.press('Escape');
  await expect(page.getByTestId('settings-baseline')).toBeVisible();
  await page.getByTestId('own-value').and(page.getByRole('button', {name: /^Mercury, Cards at the same time/})).focus();
  await page.keyboard.press('End');
  await page.keyboard.press('Home');
  await expect(page.getByTestId('all-projects-title')).toBeInViewport();
  await page.getByRole('button', { name: 'Mercury', exact: true }).press('Enter');
  await expect(page.getByRole('link', { name: 'Project settings' })).toHaveAttribute('href', '#/projects/mercury/settings');
  const detail = page.getByTestId('project-detail-value').filter({ hasText: /^4 cards$/ });
  await expect(detail).toHaveAccessibleName('Mercury, Cards at the same time, 4 cards');
  await detail.press('Enter');
  await expect(page.getByRole('spinbutton', { name: 'Cards at the same time' })).toHaveValue('4');
  await page.getByRole('button', { name: 'Back to overview' }).click();
  expect(requests).toEqual(['GET standards']);
  await page.getByTestId('workspace-settings-rail-standards').click();
  const count = page.getByTestId('standard-count-maxParallelism');
  await page.locator('label[for="standard-maxParallelism-details"]').click();
  await expect(count).toHaveAttribute('aria-expanded', 'true');
  await count.press('Space');
  await expect(count).toHaveAttribute('aria-expanded', 'false');
  await page.getByTestId('standard-count-maxParallelism').press('Enter');
  await expect(page.getByRole('region', { name: 'Cards at the same time project values' })).toContainText('Mercury');
  await page.getByRole('region', { name: 'Cards at the same time project values' }).scrollIntoViewIfNeeded();
  await page.keyboard.press('Tab');
  await checkCards(page, 'standards');
  const name = page.locator('label[for="standard-maxParallelism-details"]');
  await expect(name).toHaveCSS('font-weight', '600');
  await expect(name).toHaveCSS('font-size', '14px');
  expect(await textLeft(name)).toBeCloseTo(await textLeft(page.getByRole('heading', { name: 'Start of a run' })), 0);
  await capture(page, 'standards');
  await expect(page.getByTestId('own-values').getByRole('link', { name: 'Mercury' })).toBeVisible();
  await edit(page);
  await expect(page.getByTestId('settings-preview-dialog')).toContainText('Atlas');
  await expect(page.getByTestId('settings-preview-dialog')).toHaveCount(1);
  await expect(page.getByTestId('settings-save')).toHaveAccessibleName('Save for 4 projects');
  await expect(page.getByTestId('settings-preview-dialog')).toContainText('Mercury');
  expect(requests).not.toContain('PUT standards');
  await capture(page, 'preview');
  await page.getByTestId('settings-save').press('Enter');
  await expect(page.getByText('Changes saved.')).toBeVisible();
  await page.getByTestId('workspace-settings-rail-changes').click();
  await expect(page.getByText(/Rhea/)).toBeVisible();
  await checkCards(page, 'changes');
  const entry = page.getByTestId('history-edits').locator('strong');
  await expect(entry).toHaveCSS('font-weight', '600');
  await expect(entry).toHaveCSS('font-size', '14px');
  expect(await textLeft(entry)).toBeCloseTo(await textLeft(page.getByRole('heading', { name: 'Last changes' })), 0);
  const undo = page.getByRole('button', { name: 'Change back' });
  const resting = await undo.evaluate(node => getComputedStyle(node).backgroundColor);
  await undo.hover();
  await expect(undo).not.toHaveCSS('background-color', resting);
  await capture(page, 'changes');
  await page.getByRole('button', { name: 'Change back' }).first().press('Enter');
  await expect(page.getByTestId('settings-preview-dialog')).toContainText('5 cards → 2 cards');
  await page.getByTestId('settings-save').press('Enter');
  await expect(page.getByText('Changed back', {exact: true})).toBeVisible();
  expect(requests).toContain('POST changes/first/revert');
  await page.getByTestId('workspace-settings-rail-standards').click();
  await expect(page.getByRole('spinbutton', { name: 'Cards at the same time' })).toHaveValue('2');
  await page.getByTestId('workspace-settings-rail-models').click();
  await expect(page.getByTestId('workspace-default-agent')).toBeVisible();

  expect(errors).toEqual([]);
});

for (const status of [409, 403]) {
  test('keeps entered values on refusal ' + status, async ({ page }) => {
    const requests = await open(page, status);
    await edit(page);
    await page.getByTestId('settings-save').press('Enter');
    if (status === 409) {
      await expect(page.getByTestId('settings-preview-dialog').getByText('3 cards → 5 cards')).toBeVisible();
      expect(requests.filter(request => request === 'POST preview')).toHaveLength(2);
    } else {
      await expect(page.getByTestId('settings-preview-dialog').getByRole('alert')).toContainText('Owner');
    }
    expect(requests.filter(request => request === 'PUT standards')).toHaveLength(1);
    await page.getByRole('button', { name: 'Cancel', exact: true }).click();
    await expect(page.getByRole('spinbutton', { name: 'Cards at the same time' })).toHaveValue('5');
  });
}

test('keyboard search opens a batch row and workspace page, and the project column stays put on a phone', async ({ page }) => {
  await open(page);
  await page.setViewportSize({ width: 390, height: 900 });
  const matrix = page.getByRole('region', { name: 'Compare projects' });
  const title = page.getByTestId('project-values').first();
  const before = await title.boundingBox();
  await matrix.evaluate(node => node.scrollLeft = node.scrollWidth);
  expect(await matrix.evaluate(node => node.scrollLeft)).toBeGreaterThan(0);
  expect((await title.boundingBox())!.x).toBeCloseTo(before!.x, 0);
  await page.keyboard.press('/');
  const search = page.getByRole('searchbox', { name: 'Find a setting' });
  await expect(search).toBeFocused();
  await search.fill('Most cards in one batch');
  await page.getByRole('button', { name: /Most cards in one batch/ }).press('Enter');
  const control = page.getByRole('spinbutton', { name: 'Most cards in one batch' });
  await expect(control).toBeInViewport();
  await expect(page.getByTestId('hint-batchGate-maximumSize')).toBeVisible();
  await page.keyboard.press('/');
  await search.fill('Appearance');
  await page.getByRole('button', { name: /Workspace.*Appearance/ }).press('Enter');
  await expect(page.getByRole('combobox', { name: 'Settings section' })).toHaveValue('appearance');
});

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
  await page.getByRole('button', { name: 'More settings', exact: true }).click();
  const ids = await page.locator('[id^="standard-"]').evaluateAll(nodes => nodes.map(node => node.id.slice(9)));
  const expected = settings.map((item: { id: string }) => item.id === 'readMorningRoundAloud' ? 'dailyUpdateAloud' : item.id);
  expect([...new Set(ids.map(id => id.split('-')[0]))].sort()).toEqual([...new Set(expected)].sort());
  for (const row of settings) {
    await expect(page.locator('#standard-' + (row.id === 'readMorningRoundAloud' ? 'dailyUpdateAloud' : row.id))).toHaveAccessibleName(/.+/);
  }
  expect(calls.every(path => path === '/api/settings/standards')).toBe(true);
});

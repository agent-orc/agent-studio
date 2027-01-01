import { readStudioHint } from '../helpers/studio-hint';
import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { connectStudio } from '../helpers/touch-target';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import type { StudioVersionSnapshot } from '../../src/app/features/run-area/models/run-sources';
import { NEXT_COMMIT, STUDIO_NOW, STUDIO_SCENARIOS, type StudioScenario } from '../../src/app/features/run-area/testing/studio-version-fixtures';

/** AGT-5538: the Studio version tab on a mocked API with the answers of the real routes. */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', 'test-results'), 'studio-version');
const ROUTE = '**/api/operations/studio-version';
const THEMES: readonly Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });

interface Mock {
  version: StudioVersionSnapshot | null;
  readonly changes: { method: string; path: string; body: unknown }[];
  /** Page errors and console errors; the error dialog of the app also writes to the console. */
  readonly errors: string[];
}

async function open(page: Page, scenario: StudioScenario, hash = '#/delivery/studio-version'): Promise<Mock> {
  const mock: Mock = { version: scenario.version, changes: [], errors: [] };
  page.on('pageerror', error => mock.errors.push(error.message));
  page.on('console', entry => { if (entry.type() === 'error') mock.errors.push(`${entry.text()} ${entry.location().url}`); });
  await page.clock.setFixedTime(new Date(STUDIO_NOW));
  await page.route('**/api/**', route => route.fulfill({ json: [] }));
  // The shell compares its build with the server; the mocked server has no such route.
  await page.route('**/healthz', route => route.fulfill({ contentType: 'text/plain', body: 'Healthy' }));
  await stubMockedStudioSession(page, { workspaces: true });
  // Without a connected hub the shell shows its banner "Backend not reachable".
  await connectStudio(page);
  await page.route('**/api/v1/studio/board**', route => route.fulfill({ json: {} }));
  await page.route('**/api/environment', route => route.fulfill({ json: { isDev: false, devTools: {} } }));
  await page.route('**/api/v1/studio/runner/status**', route => route.fulfill({ json: { projects: {} } }));
  await page.route('**/api/usage/cockpit**', route => route.fulfill({ json: { generatedAt: STUDIO_NOW, clis: [], runs: [], slots: [], cost: null, sources: {} } }));
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  await page.route('**/api/cli/quota**', route => route.fulfill({ json: { ttlSeconds: 600, snapshots: [] } }));
  await page.route('**/api/cli/usage**', route => route.fulfill({ json: { sessions: [] } }));
  await page.route('**/api/diagnostics/api-stalls**', route => route.fulfill({ json: { status: 'ok', recent: [] } }));
  await page.route('**/api/deploy/matrix', route => route.fulfill({ json: { projects: [{ projectId: 'Studio', statuses: [], tenantStatuses: [],
    installation: { version: '0.9.61', commit: scenario.instance.live!.commitSha, sinceUtc: null, components: [] } }] } }));
  await page.route('**/api/projects/Studio/deploy/instance', route => route.fulfill({ json: scenario.instance }));
  await page.route('**/api/operations/deploy-records**', route => route.fulfill({ json: { items: scenario.records, total: scenario.records.length, offset: 0, limit: 25 } }));
  await page.route(ROUTE, route => mock.version ? route.fulfill({ json: mock.version }) : route.fulfill({ status: 502, body: '' }));
  await page.route(`${ROUTE}/**`, route => {
    const request = route.request();
    mock.changes.push({ method: request.method(), path: new URL(request.url()).pathname, body: request.postDataJSON() });
    const version = mock.version!;
    if (request.url().endsWith('/hold')) {
      const { on } = request.postDataJSON() as { on: boolean };
      mock.version = { ...version, settings: { ...version.settings, hold: { ...version.settings.hold, on, byName: 'Robin Owner', atUtc: STUDIO_NOW } } };
    } else if (request.url().endsWith('/start')) {
      mock.version = { ...version, decision: { result: 'may-start', reason: null, earliestUtc: null, facts: [] },
        next: { ...version.next!, start: { commit: NEXT_COMMIT, by: 'human:owner', byName: 'Robin Owner', atUtc: STUDIO_NOW } } };
    }
    return route.fulfill({ json: mock.version });
  });
  await page.goto(`/${hash}`);
  return mock;
}

const item = (page: Page, id: string) => page.getByTestId(`studio-version-${id}`);

/** No part of the page may be wider than the page, also when an ancestor hides the rest. */
async function expectNoSidewaysScroll(page: Page): Promise<void> {
  expect(await page.getByTestId('run-studio-version').evaluate(root => {
    const edge = Math.min(root.getBoundingClientRect().right, window.innerWidth) + 1;
    return [document.documentElement, ...root.querySelectorAll('*')]
      .filter(node => node === document.documentElement ? node.scrollWidth > window.innerWidth
        : getComputedStyle(node).position !== 'absolute' && node.getBoundingClientRect().right > edge)
      .map(node => `${node.tagName}.${node.getAttribute('class') ?? ''}`);
  })).toEqual([]);
}

/** Every control of the page is at least 44 px high on the phone; the row of a card opens the card. */
async function expectRoomForAFinger(page: Page): Promise<void> {
  expect(await page.getByTestId('run-studio-version').evaluate(root => [...root.querySelectorAll('button, a, input')]
    .map(node => ({ name: node.textContent!.trim() || node.tagName, height: (node.closest('li, label') ?? node).getBoundingClientRect().height }))
    .filter(control => control.height < 44))).toEqual([]);
}

const STATES = [
  { name: 'running', label: 'Running', notice: null },
  { name: 'hold', label: 'On hold', notice: 'New versions are on hold' },
  { name: 'owner', label: 'Waits for the Owner', notice: 'This version waits for you' },
  { name: 'went-back', label: 'Went back', notice: 'Studio went back to the old version' },
] as const;

for (const state of STATES) {
  for (const width of [1440, 390]) {
    test(`shows ${state.name} at ${width} px in light and dark`, async ({ page }) => {
      mkdirSync(RESULTS, { recursive: true });
      await page.setViewportSize({ width, height: 900 });
      const { version, errors } = await open(page, STUDIO_SCENARIOS[state.name]);
      await expect(item(page, 'state')).toHaveText(state.label);
      expect(await readStudioHint(item(page, 'commit'))).toBe(version!.next?.commit ?? NEXT_COMMIT);
      await expect(item(page, 'step')).toHaveCount(8);
      await expect(item(page, 'card-count')).toHaveText('6 cards');
      if (state.notice) await expect(item(page, 'notice').first()).toContainText(state.notice);
      await expect(item(page, 'start')).toHaveCount(state.name === 'owner' ? 1 : 0);
      for (const theme of THEMES) {
        await setTheme(page, theme);
        await page.evaluate(() => document.fonts.ready);
        // The shell fades its colours after a theme change.
        await page.waitForTimeout(400);
        await expectNoSidewaysScroll(page);
        if (width === 390) await expectRoomForAFinger(page);
        await expect(page.getByTestId('offline-banner-state')).toHaveCount(0);
        await page.screenshot({ path: resolve(RESULTS, `${state.name}-${width}-${theme}.png`) });
        // The page scrolls inside the shell, so a full picture needs a window as high as its content.
        const height = await page.getByTestId('run-studio-version').evaluate(root => Math.ceil(root.scrollHeight) + 160);
        await page.setViewportSize({ width, height: Math.max(900, height) });
        await page.screenshot({ path: resolve(RESULTS, `${state.name}-${width}-${theme}-page.png`) });
        await page.setViewportSize({ width, height: 900 });
      }
      expect(errors).toEqual([]);
    });
  }
}

test('is the first Delivery tab while Delivery still opens Environments', async ({ page }) => {
  await open(page, STUDIO_SCENARIOS.nothing, '#/overview');
  await page.getByTestId('studio-nav-delivery').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/delivery');
  await expect(page.getByRole('tab').first()).toHaveText('Studio version');
  await page.getByTestId('studio-view-tab-studio-version').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/delivery/studio-version');
  await expect(item(page, 'notice')).toContainText('No version is prepared');
});

for (const width of [1440, 390]) {
  test(`holds and releases with the keyboard at ${width} px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    const mock = await open(page, STUDIO_SCENARIOS.nothing);
    const hold = page.getByRole('switch', { name: 'Hold new versions' });
    await expect(hold).not.toBeChecked();
    for (let press = 0; press < 80 && !(await hold.evaluate(node => node === document.activeElement)); press++) await page.keyboard.press('Tab');
    await expect(hold).toBeFocused();
    await page.keyboard.press('Space');
    await expect(item(page, 'message')).toHaveText('New versions are on hold.');
    await expect(hold).toBeChecked();
    await expect(hold).toBeFocused();
    await expect(item(page, 'notice').first()).toContainText('Held by Robin Owner');
    await page.keyboard.press('Space');
    await expect(item(page, 'message')).toHaveText('The hold is off.');
    await expect(hold).not.toBeChecked();
    expect(mock.changes.map(change => change.body)).toEqual([{ on: true }, { on: false }]);
    await expectNoSidewaysScroll(page);
    expect(mock.errors).toEqual([]);
  });
}

test('starts the stored commit only when the Owner presses the button', async ({ page }) => {
  const mock = await open(page, STUDIO_SCENARIOS.owner);
  await expect(item(page, 'next')).toContainText('the next version contains the same changes unless a card takes them out.');
  expect(mock.changes).toEqual([]);
  await item(page, 'start').click();
  await expect(item(page, 'state')).toHaveText('Ready to switch');
  await expect(item(page, 'notice')).toContainText('Started by Robin Owner');
  await expect(item(page, 'start')).toHaveCount(0);
  expect(mock.changes).toEqual([{ method: 'POST', path: '/api/operations/studio-version/start', body: { commit: NEXT_COMMIT } }]);
});

test('says that the check has no result, and that Studio could not be read', async ({ page }) => {
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  const mock = await open(page, STUDIO_SCENARIOS['no-check-result']);
  await expect(item(page, 'notice')).toContainText('The full check gave no result');
  await page.screenshot({ path: resolve(RESULTS, 'no-check-result-1440-light.png') });
  expect(mock.errors).toEqual([]);
  mock.version = null;
  await page.reload();
  await expect(item(page, 'unreadable')).toContainText('Studio could not be read');
  await expect(item(page, 'hold')).toHaveCount(0);
  // The browser itself reports the 502 of the stored state; nothing else may fail.
  expect(mock.errors.filter(error => !error.endsWith('/api/operations/studio-version'))).toEqual([]);
  await page.screenshot({ path: resolve(RESULTS, 'unreadable-1440-light.png') });
});

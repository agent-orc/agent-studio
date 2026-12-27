import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { setTheme } from '../helpers/theme';
import { SNAPSHOT, FIXTURE_NOW } from '../../src/mockups/usage-chips/app/usage-chips.fixtures';

/** AGT-5404: shared status labels are centred and stay on one line; the footer names providers without account codes. */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', 'test-results'), 'status-labels',
  process.env['STATUS_LABEL_STAGE'] ?? 'after');
const TONES = ['success', 'warning', 'danger', 'info', 'neutral', 'running'];
const TOLERANCE = 0.5;
/** Distance without floating point noise. */
const off = (distance: number) => Math.round(Math.abs(distance) * 1000) / 1000;
const ACCOUNT_CODES = ['35fab8f2'.repeat(8), 'd7bc6b19'.repeat(8), '91c0aa47'.repeat(8)];
const SHA = 'b'.repeat(40);

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo', 'Runs on the isolated demo stack.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.route('**/api/develop-states', route => route.fulfill({
    json: [{ project: 'Demo App', developState: 'running', lastGreenSha: SHA }],
  }));
  await page.route('**/api/deploy/matrix', route => route.fulfill({ json: { projects: [{
    projectId: 'PROJ-001', statuses: [], tenantStatuses: [],
    installation: {
      version: '0.9.6', commit: SHA, sinceUtc: '2026-12-13T10:52:30Z', branch: 'develop', tip: SHA, verification: null,
      components: [
        { id: 'studio-api', name: 'Studio API', machine: 'runner-01', version: '0.9.6', commit: SHA, health: 'Responding' },
        { id: 'gate:g1', name: 'gate-01 · gate', machine: 'gate-01', version: null, commit: null, health: 'Reporting', seenAtUtc: '2026-12-13T11:00:00Z' },
      ],
    },
  }] } }));
  await page.route(/\/api\/(v1\/studio\/board|tasks\/grouped)(\?|$)/, async route => {
    const response = await route.fetch();
    if (!response.ok()) return route.fulfill({ response });
    const board = await response.json();
    const task = Object.values(board).flat()[0] as Record<string, unknown>;
    board.escalated = [{ ...task, id: 'DEMO-90', key: 'DEMO-90', displayKey: 'DEMO-90', taskKey: 'DEMO-90', state: '5-escalated',
      parkedBlocker: { blockerType: 'review-infrastructure', reason: 'The review host lost its connection.', parkedAt: '2026-12-13T10:00:00Z' } }];
    return route.fulfill({ response, json: board });
  });
});

/** Vertical middles of the frame, the drawn icon and the text box, in CSS pixels. */
async function middles(indicator: Locator) {
  return indicator.evaluate(frame => {
    const middle = (element: Element) => {
      const box = element.getBoundingClientRect();
      return box.top + box.height / 2;
    };
    const label = frame.querySelector('.status-indicator__label')!;
    const text = document.createRange();
    text.selectNodeContents(label);
    const box = text.getBoundingClientRect();
    return {
      name: label.textContent!.trim(),
      frame: middle(frame), icon: middle(frame.querySelector('svg')!), text: box.top + box.height / 2,
      lines: new Set([...text.getClientRects()].map(rect => Math.round(rect.top))).size,
    };
  });
}

async function expectCentred(indicators: Locator, context: string): Promise<void> {
  await expect(indicators.first()).toBeVisible();
  for (const indicator of await indicators.all()) {
    if (!(await indicator.isVisible())) continue;
    const at = await middles(indicator);
    expect.soft(off(at.icon - at.frame), `${context}: icon of "${at.name}"`).toBeLessThanOrEqual(TOLERANCE);
    expect.soft(off(at.text - at.frame), `${context}: text of "${at.name}"`).toBeLessThanOrEqual(TOLERANCE);
    expect.soft(at.lines, `${context}: lines of "${at.name}"`).toBe(1);
  }
}

test('frame, icon and text share one vertical middle for every tone in both sizes', async ({ page }) => {
  await page.goto('/#/style-system');
  await expect(page.getByTestId('studio-view-title')).toBeVisible({ timeout: 30_000 });
  await page.evaluate(() => document.fonts.ready);
  for (const zoom of [1, 1.25, 1.5]) {
    await page.evaluate(value => { document.documentElement.style.zoom = String(value); }, zoom);
    for (const size of ['normal', 'compact']) {
      for (const tone of TONES) {
        for (const wrap of [false, true]) {
          const sample = page.getByTestId(`style-status-${size}${wrap ? '-wrap' : ''}-${tone}`);
          await expect(sample).toHaveAttribute('data-tone', tone);
          await expectCentred(sample, `${size}${wrap ? ' wrap' : ''} at ${zoom * 100} %`);
        }
      }
    }
  }
});

const PAGES = [
  { name: 'delivery', path: 'delivery', ready: 'run-installation-environment', scope: 'run-delivery' },
  { name: 'operations', path: 'operations', ready: 'run-escalation-row', scope: 'run-operations-escalations' },
  { name: 'documents', path: 'workbenches', ready: 'document-board', scope: 'document-board' },
  { name: 'style-system', path: 'style-system', ready: 'studio-view-title', scope: null },
];

async function openWithUsage(page: Page): Promise<void> {
  await page.clock.setFixedTime(FIXTURE_NOW);
  await page.route('**/api/usage/cockpit**', route => {
    const snapshot = structuredClone(SNAPSHOT);
    const [claude, codex] = ['claude', 'codex'].map(id => snapshot.clis.find(cli => cli.cliId === id)!);
    const old = new Date(FIXTURE_NOW - 9 * 86_400_000).toISOString();
    snapshot.clis = [
      { ...claude, subscriptionKey: ACCOUNT_CODES[0] },
      { ...codex, subscriptionKey: ACCOUNT_CODES[1] },
      { ...codex, subscriptionKey: ACCOUNT_CODES[2], fetchedAt: old,
        windows: codex.windows.map(window => ({ ...window, resetAtUtc: old })) },
    ];
    const cost = snapshot.cost!;
    cost.todayUsd = 0;
    cost.coverage = { ...cost.coverage, status: 'partial', reason: 'Two project ledgers could not be read.' };
    cost.projects.filter(project => project.projectId).forEach((project, index) => {
      project.coverage = { ...project.coverage, status: index < 2 ? 'partial' : 'complete' };
    });
    return route.fulfill({ json: snapshot });
  });
}

test('labels stay centred on one line on the pages, with evidence at three widths', async ({ page }) => {
  test.setTimeout(300_000);
  await openWithUsage(page);
  const before = process.env['STATUS_LABEL_STAGE'] === 'before';
  for (const view of PAGES) {
    await page.goto(`/#/${view.path}`);
    await expect(page.getByTestId(view.ready).first()).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId('footer-usage-claude')).toBeVisible();
    if (!before) {
      const bar = page.getByTestId('status-bar');
      expect(await page.getByTestId('footer-usage-claude').innerText()).toMatch(/^Claude\s+7%$/);
      expect(await page.getByTestId('footer-usage-codex').innerText()).toMatch(/^Codex\s+15%$/);
      expect(await page.getByTestId('footer-usage-cost').innerText()).toMatch(/^Today\s+\$0\.00$/);
      expect(await bar.innerText()).not.toMatch(/35fab8f2|d7bc6b19|91c0aa47|stale|Partial/);
    }
    for (const width of [1280, 1440, 1920]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.evaluate(() => document.fonts.ready);
        await page.screenshot({ path: resolve(RESULTS, `${view.name}-${width}-${theme}.png`), animations: 'disabled' });
        await page.getByTestId('status-bar').screenshot({ path: resolve(RESULTS, `status-bar-${width}-${theme}.png`), animations: 'disabled' });
      }
      const measured = [page.getByTestId('board-develop-state')];
      if (view.scope) measured.push(page.getByTestId(view.scope).locator('.status-indicator'));
      for (const labels of measured) {
        if (before) console.log(view.name, width, JSON.stringify(await Promise.all((await labels.all()).slice(0, 6).map(middles))));
        else await expectCentred(labels, `${view.name} at ${width} px`);
      }
    }
  }
});

test('the note icon explains itself in one sentence and a cut-off label shows its full text', async ({ page }) => {
  await openWithUsage(page);
  await page.goto('/#/workbenches');
  const note = page.getByTestId('status-bar-stale');
  await note.hover({ timeout: 30_000 });
  const tooltip = page.getByRole('tooltip');
  await expect(tooltip).toHaveText(/costs.*, and one account has only an old quota reading\.$/);
  await page.screenshot({ path: resolve(RESULTS, 'note-tooltip-1440-light.png') });
  await note.click();
  await expect(tooltip).toHaveCount(0);
  await expect(page.getByTestId('status-bar-stale-details')).toContainText('subscription 91c0aa47');
  await page.screenshot({ path: resolve(RESULTS, 'note-panel-1440-light.png') });
  await page.keyboard.press('Escape');
  await page.mouse.move(1, 1);

  const label = page.getByTestId('document-board').locator('.status-indicator').first();
  await label.evaluate(element => { element.style.maxWidth = '48px'; });
  const text = (await label.innerText()).trim();
  await label.hover();
  await expect(tooltip).toHaveText(text);
  expect((await middles(label)).lines).toBe(1);
});

import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * Operations Distribution view (AGT-5248) on Studio's isolated demo stack.
 * The quota distribution routes are faked with the Dossier's morning of
 * 15 December 2026: Claude weekly at 95 % two hours before its reset, Codex
 * weekly at 12 %. The fake ends a move on undo the way the backend does, so
 * the next read no longer lists it.
 */
const RESULTS = process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5248');
const THEMES: readonly Theme[] = ['light', 'dark'];
const WIDTHS = [{ width: 1440, height: 900 }, { width: 390, height: 844 }] as const;

const OUTLOOK = [
  { cliType: 'claude', subscriptionKey: 'claude-max-team', windowLabel: 'Weekly', usedPct: 95, resetAt: '2026-12-15T12:00:00Z',
    hoursToReset: 2, capPct: 100, codingCapPct: 90, headroomPoints: 3, projectedAtResetPct: 96, unusedAtResetPoints: 4,
    projectionWarning: null, evidence: 'fresh', medianPointsPerCard: 0.8 },
  { cliType: 'claude', subscriptionKey: 'claude-max-team', windowLabel: '5-hour', usedPct: 41, resetAt: '2026-12-15T13:00:00Z',
    hoursToReset: 3, capPct: 100, codingCapPct: 90, headroomPoints: 49, projectedAtResetPct: 60, unusedAtResetPoints: 40,
    projectionWarning: null, evidence: 'fresh', medianPointsPerCard: 2.1 },
  { cliType: 'codex', subscriptionKey: 'codex-pro', windowLabel: 'Weekly', usedPct: 12, resetAt: '2026-12-21T00:00:00Z',
    hoursToReset: 134, capPct: 100, codingCapPct: 90, headroomPoints: 78, projectedAtResetPct: 31, unusedAtResetPoints: 69,
    projectionWarning: null, evidence: 'fresh', medianPointsPerCard: 0.6 },
];

const FROM = { cliType: 'codex', model: 'gpt-6.2-sol', thinkingLevel: 'high' };

function move(id: string, cardKey: string, reason: string) {
  return { id, cardKey, project: 'Demo App', targetCli: 'claude', model: 'claude-opus-5', thinkingLevel: 'high',
    until: '2026-12-15T12:00:00Z', endsAtUsedPct: 98, roundId: '20261215T100000Z-a1', decisionRecordId: 'DEC-INST-41',
    reason, setBy: 'system:quota-distribution', setAt: '2026-12-15T10:00:00Z', from: FROM };
}

const STEP_MOVES = [['step-1', 'aspect-code-quality', 'Code quality'], ['step-2', 'aspect-security', 'Security']]
  .map(([id, stepId, stepName]) => ({ id, project: 'Demo App', pipelineType: 'task', stepId, stepName, targetCli: 'claude',
    model: 'claude-opus-5', thinkingLevel: 'high', until: '2026-12-15T12:00:00Z', roundId: '20261215T100000Z-a1',
    decisionRecordId: 'DEC-INST-41', reason: 'use-before-reset', setBy: 'system:quota-distribution',
    setAt: '2026-12-15T10:00:00Z', status: 'active', changeId: `sr-${id}`, from: FROM }));

const WINDOW_STATES = [
  { cliType: 'claude', subscriptionKey: 'claude-max-team', windowLabel: 'Weekly', resetAt: '2026-12-15T12:00:00Z', state: 'use-before-reset', effectiveCeiling: 98, moveLimit: 3 },
  { cliType: 'claude', subscriptionKey: 'claude-max-team', windowLabel: '5-hour', resetAt: '2026-12-15T13:00:00Z', state: 'normal', effectiveCeiling: 90, moveLimit: 0 },
  { cliType: 'codex', subscriptionKey: 'codex-pro', windowLabel: 'Weekly', resetAt: '2026-12-21T00:00:00Z', state: 'normal', effectiveCeiling: 90, moveLimit: 0 },
];

function round(id: string, at: string, overrides: Record<string, unknown>) {
  return { id, at, trigger: 'quota.reset-headroom', mode: 'rules', status: 'applied', ruleRevision: 'quota-distribution-rules.2026.12.1',
    chooser: 'rules', applies: true, readings: OUTLOOK, windows: WINDOW_STATES, allowedMoves: [],
    refusedCandidates: [{ kind: 'card-move', subject: 'DEMO-9', reason: 'hard-pin' }],
    chosenMoves: ['DEMO-3', 'DEMO-7', 'DEMO-12'].map((cardKey, index) => ({
      action: { kind: 'card-move', subject: cardKey }, project: 'Demo App', moveId: `move-${index + 1}`, result: 'applied', undo: null })),
    skipReason: null, repeats: 0, decisionRecordId: 'DEC-INST-41', applied: true, ...overrides };
}

const ROUNDS = [
  round('20261215T100000Z-a1', '2026-12-15T10:00:00Z', {}),
  round('20261215T094500Z-b2', '2026-12-15T09:45:00Z', { mode: 'shadow', status: 'recorded', applies: false, applied: false,
    trigger: 'schedule', decisionRecordId: 'DEC-INST-40', chosenMoves: [] }),
  round('20261214T220000Z-c3', '2026-12-14T22:00:00Z', { status: 'skipped', trigger: 'schedule', windows: [], chosenMoves: [],
    refusedCandidates: [], skipReason: 'single-provider', repeats: 4, decisionRecordId: null, applied: false }),
];

/** Fake the distribution routes; returns the ids the view undid. */
async function fakeDistribution(page: Page, mode = { mode: 'rules', canChange: true }): Promise<string[]> {
  const undone: string[] = [];
  const active = [move('move-1', 'DEMO-3', 'use-before-reset'), move('move-2', 'DEMO-7', 'use-before-reset'),
    move('move-3', 'DEMO-12', 'fit-match')];
  let current = mode.mode;
  await page.route('**/api/cli/quota/outlook', route => route.fulfill({ json: OUTLOOK }));
  await page.route('**/api/quota-distribution/active', route =>
    route.fulfill({ json: active.filter(entry => !undone.includes(entry.id)) }));
  // Ended step moves stay in the list with their status, as the backend returns them.
  const steps = () => STEP_MOVES.map(entry => undone.includes(entry.id) ? { ...entry, status: 'restored', endReason: 'undone' } : entry);
  await page.route('**/api/quota-distribution/step-moves', route => route.fulfill({ json: steps() }));
  await page.route('**/api/quota-distribution/step-moves/*/undo', route => {
    const id = decodeURIComponent(route.request().url().split('/step-moves/')[1].split('/undo')[0]);
    if (!STEP_MOVES.some(entry => entry.id === id)) return route.fulfill({ status: 404 });
    if (!undone.includes(id)) undone.push(id);
    return route.fulfill({ json: steps().find(entry => entry.id === id) });
  });
  await page.route(/\/api\/quota-distribution\/rounds(\?|$)/, route => route.fulfill({ json: ROUNDS }));
  await page.route('**/api/quota-distribution/moves/*/undo', route => {
    const id = decodeURIComponent(route.request().url().split('/moves/')[1].split('/undo')[0]);
    const ended = active.find(entry => entry.id === id);
    if (!ended) return route.fulfill({ status: 404 });
    if (!undone.includes(id)) undone.push(id);
    return route.fulfill({ json: { ...ended, endReason: 'undone', endedAt: '2026-12-15T10:20:00Z', endedBy: 'human:owner' } });
  });
  await page.route('**/api/model-selection/policy/quota-distribution', route => {
    if (route.request().method() === 'PUT') {
      current = (route.request().postDataJSON() as { mode: string }).mode;
      return route.fulfill({ json: { mode: current } });
    }
    return route.fulfill({ json: { mode: current, canChange: mode.canChange } });
  });
  return undone;
}

async function settle(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  await expect(page.getByTestId('distribution-window-row')).toHaveCount(3, { timeout: 30_000 });
  await page.waitForTimeout(300);
}

let browserErrors: string[] = [];
/** Console errors a test provokes on purpose. */
let expectedErrors: string[] = [];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(180_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  browserErrors = [];
  expectedErrors = [];
  page.on('pageerror', error => browserErrors.push(error.message));
  page.on('console', message => {
    const text = `${message.location().url} ${message.text()}`;
    if (message.type() === 'error' && !expectedErrors.some(expected => text.includes(expected))) browserErrors.push(text);
  });
  await page.setViewportSize({ width: 1440, height: 900 });
});

test.afterEach(() => expect(browserErrors).toEqual([]));

test('the Operations sidebar opens Distribution and undoing a move removes it from the active moves', async ({ page }) => {
  const undone = await fakeDistribution(page);
  await page.goto('/#/operations');
  await expect(page.getByTestId('run-operations')).toBeVisible({ timeout: 30_000 });
  await page.getByTestId('studio-view-tab-distribution').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/operations/distribution');
  await settle(page);

  const rows = page.getByTestId('distribution-move-row');
  await expect(rows).toHaveCount(3);
  await page.screenshot({ path: resolve(RESULTS, 'distribution-undo-before-light-1440.png') });
  const target = page.locator('[data-testid="distribution-move-row"][data-move-id="move-2"]');
  await expect(target).toContainText('DEMO-7');
  await expect(target.getByRole('link', { name: 'DEC-INST-41' })).toHaveAttribute('href', '#/decisions/DEC-INST-41');

  await target.getByRole('button', { name: 'Undo the move of DEMO-7' }).click();
  await expect(target).toHaveCount(0);
  await expect(rows).toHaveCount(2);
  await expect(page.getByTestId('distribution-moves-count')).toHaveText('4');
  expect(undone).toEqual(['move-2']);
  await page.screenshot({ path: resolve(RESULTS, 'distribution-undo-after-light-1440.png') });

  // The next read confirms it: the backend no longer lists the move.
  await page.reload();
  await settle(page);
  await expect(page.getByTestId('distribution-move-row')).toHaveCount(2);
  await expect(page.locator('[data-move-id="move-2"]')).toHaveCount(0);
});

test('undoing a review step move empties its group row by row', async ({ page }) => {
  const undone = await fakeDistribution(page);
  await page.goto('/#/operations/distribution');
  await settle(page);
  const rows = page.getByTestId('distribution-step-row');
  await expect(rows).toHaveCount(2);
  await expect(rows.first()).toContainText('codex/gpt-6.2-sol/high → claude/claude-opus-5/high');
  await page.getByRole('button', { name: 'Undo the move of Code quality in Demo App' }).click();
  await expect(rows).toHaveCount(1);
  await page.getByRole('button', { name: 'Undo the move of Security in Demo App' }).click();
  await expect(page.getByTestId('distribution-steps-empty')).toHaveText('No review step is moved.');
  await expect(page.getByTestId('distribution-move-row')).toHaveCount(3);
  expect(undone).toEqual(['step-1', 'step-2']);
});

test('a failed refresh keeps the last values and names their time', async ({ page }) => {
  // The faked 503 answers, and the live connection that sees the clock jump a minute.
  expectedErrors = ['status of 503', 'Server timeout elapsed without receiving a message from the server'];
  await page.clock.install({ time: new Date('2026-12-15T05:41:10Z') });
  await fakeDistribution(page);
  await page.goto('/#/operations/distribution');
  await expect(page.getByTestId('distribution-step-row')).toHaveCount(2, { timeout: 30_000 });
  const read = await page.evaluate(() => new Date().toISOString().slice(11, 16));
  const fail = (route: Route) => route.fulfill({ status: 503 });
  const urls = ['**/api/cli/quota/outlook', '**/api/quota-distribution/**', '**/api/model-selection/policy/quota-distribution'];
  for (const url of urls) await page.route(url, fail);
  await page.clock.runFor(61_000);
  const line = page.getByTestId('distribution-stale');
  await expect(line).toHaveText(`Not refreshed since ${read} UTC. The last values are shown.`);
  await expect(page.getByTestId('distribution-move-row')).toHaveCount(3);
  await expect(page.getByTestId('distribution-step-row')).toHaveCount(2);
  for (const theme of THEMES) {
    await setTheme(page, theme);
    for (const size of WIDTHS) {
      await page.setViewportSize(size);
      await expect(line).toBeInViewport();
      await page.screenshot({ path: resolve(RESULTS, `distribution-stale-${theme}-${size.width}.png`) });
    }
  }
  for (const url of urls) await page.unroute(url, fail);
  await page.clock.runFor(60_000);
  await expect(line).toHaveCount(0);
});

test('a session without settings write sees the mode read-only', async ({ page }) => {
  await fakeDistribution(page, { mode: 'shadow', canChange: false });
  await page.goto('/#/operations/distribution');
  await settle(page);
  await expect(page.getByTestId('distribution-mode-value')).toHaveText('Shadow');
  await expect(page.getByTestId('distribution-mode-rules')).toHaveCount(0);
});

for (const theme of THEMES) {
  test(`captures the Distribution view in ${theme} at 1440 and 390 CSS pixels`, async ({ page }) => {
    await fakeDistribution(page);
    await page.goto('/#/operations/distribution');
    await setTheme(page, theme);
    for (const size of WIDTHS) {
      await page.setViewportSize(size);
      await settle(page);
      if (size.width === 1440) {
        await page.getByTestId('distribution-step-row').last().scrollIntoViewIfNeeded();
        await page.screenshot({ path: resolve(RESULTS, `distribution-${theme}-1440-moves.png`) });
      }
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(overflow).toBeLessThanOrEqual(0);
      await page.screenshot({ path: resolve(RESULTS, `distribution-${theme}-${size.width}.png`), fullPage: true });
    }
    // The phone viewport shows the windows; the moves and rounds follow below it.
    const steps = page.getByTestId('distribution-step-row');
    await expect(steps).toHaveCount(2);
    const text = await steps.first().getByText('→').boundingBox();
    const button = await steps.first().getByTestId('distribution-step-undo').boundingBox();
    expect(button!.y).toBeGreaterThanOrEqual(text!.y + text!.height);
    expect(button!.height).toBeGreaterThanOrEqual(44);
    await steps.last().scrollIntoViewIfNeeded();
    await page.screenshot({ path: resolve(RESULTS, `distribution-${theme}-390-moves.png`) });
  });
}

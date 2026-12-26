import { expect, test, type Page } from '@playwright/test';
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

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(180_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
});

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
  await expect(page.getByTestId('distribution-moves-count')).toHaveText('2');
  expect(undone).toEqual(['move-2']);
  await page.screenshot({ path: resolve(RESULTS, 'distribution-undo-after-light-1440.png') });

  // The next read confirms it: the backend no longer lists the move.
  await page.reload();
  await settle(page);
  await expect(page.getByTestId('distribution-move-row')).toHaveCount(2);
  await expect(page.locator('[data-move-id="move-2"]')).toHaveCount(0);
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
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(overflow).toBeLessThanOrEqual(0);
      await page.screenshot({ path: resolve(RESULTS, `distribution-${theme}-${size.width}.png`), fullPage: true });
    }
    // The phone viewport shows the windows; the moves and rounds follow below it.
    await page.getByTestId('distribution-moves').scrollIntoViewIfNeeded();
    await page.screenshot({ path: resolve(RESULTS, `distribution-${theme}-390-moves.png`) });
  });
}

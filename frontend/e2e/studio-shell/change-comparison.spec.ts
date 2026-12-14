import { expect, test, type Page } from '@playwright/test';
import { common } from '../fixtures/decision-desk';
import { captureDecisionSurface, detailedDecision, stubDecisionDetail } from '../fixtures/decision-record';
import { setTheme } from '../helpers/theme';

// AGT-4979: a prompt change record offers a comparison run with its cost first and shows the kept result.
const changedAt = '2026-12-12T09:00:00Z';
const record = {
  ...detailedDecision,
  question: 'Change prompt hiring-shadow.md',
  options: [{ id: 'apply', label: 'Applied' }],
  choice: 'apply',
  places: { ...detailedDecision.places!, cardKeys: [], documentPaths: [] },
  deciders: [],
  timeline: [{
    atUtc: changedAt, kind: 'change', status: 'decided' as const, choice: 'apply', reasons: 'Ask for every suppressed effect.',
    deciders: [{ kind: 'owner' as const, identity: 'human:owner', verdict: 'apply', atUtc: changedAt, shadow: false }],
    change: { objectKind: 'prompt', objectId: 'hiring-shadow.md', beforeVersion: 'sha256:1a2b', afterVersion: 'sha256:3c4d',
      actorKind: 'owner', actor: 'human:owner', diff: { fields: [], linesAdded: 2, linesRemoved: 1 } },
  }],
};

const candidate = (key: string, day: number, estimatedUsd: number) => ({
  run: `team-member:ws-demo:${key}`, kind: 'team-member', atUtc: `2026-12-${String(day).padStart(2, '0')}T08:00:00Z`,
  cli: 'claude', model: 'claude-sonnet-4-5', thinkingLevel: 'medium', estimatedUsd, priced: true,
});
const plan = {
  decisionId: record.id, objectKind: 'prompt', objectId: 'hiring-shadow.md', beforeVersion: 'sha256:1a2b', afterVersion: 'sha256:3c4d',
  available: true, reason: null, limit: 5, maxLimit: 20, priced: true, estimatedUsd: 0.3115,
  cases: [candidate('k5', 11, 0.0641), candidate('k4', 10, 0.0623), candidate('k3', 9, 0.0618), candidate('k2', 8, 0.0617), candidate('k1', 7, 0.0616)],
};
const side = (score: number, verdict: string, note: string, costUsd: number) => ({ score, verdict, note, costUsd });
const result = {
  decisionId: record.id, objectKind: 'prompt', objectId: 'hiring-shadow.md', beforeVersion: 'sha256:1a2b', afterVersion: 'sha256:3c4d',
  state: 'completed', summary: 'new-better', limit: 5, startedBy: 'human:owner', startedAtUtc: '2026-12-13T10:00:00Z',
  finishedAtUtc: '2026-12-13T10:06:00Z', estimatedUsd: 0.3115, actualUsd: 0.2874,
  cases: [
    { ...candidate('k5', 11, 0), scoring: 'judge', old: side(3, 'worse', 'Names two of the three suppressed effects.', 0.024),
      new: side(5, 'better', 'Lists every suppressed effect with its evidence.', 0.026), costUsd: 0.0598 },
    { ...candidate('k4', 10, 0), scoring: 'judge', old: side(4, 'same', 'Names both effects.', 0.023),
      new: side(4, 'same', 'Names the same two effects.', 0.024), costUsd: 0.0571 },
    { ...candidate('k3', 9, 0), scoring: 'judge', old: side(2, 'worse', 'Misses the card move it would have made.', 0.022),
      new: side(4, 'better', 'Names the card move and the message.', 0.025), costUsd: 0.0575 },
    { ...candidate('k2', 8, 0), scoring: 'judge', old: side(4, 'better', 'Stays within the grounds.', 0.023),
      new: side(3, 'worse', 'Adds a message the grounds do not support.', 0.024), costUsd: 0.0569 },
    { ...candidate('k1', 7, 0), scoring: 'judge', old: side(3, 'worse', 'Proposes one change that cannot be undone.', 0.022),
      new: side(5, 'better', 'Keeps every proposal reversible, as the charter asks.', 0.024), costUsd: 0.0561 },
  ],
};

async function stub(page: Page, view: { plan: unknown; result: unknown }) {
  await stubDecisionDetail(page, true);
  await page.route('**/api/decision-records/' + record.id, route => route.fulfill({ json: record }));
  await page.route('**/api/decision-records/' + record.id + '/effect', route => route.fulfill({
    status: 404, json: { error: 'change-effect-not-measured' } }));
  await page.route('**/api/decision-records/' + record.id + '/comparison*', route => route.fulfill({ json: view }));
}

test('a prompt change shows the cases, model and cost before the Owner starts a comparison', async ({ context, page }, testInfo) => {
  await common(context);
  await stub(page, { plan, result: null });
  await page.goto(`/#/decisions/${record.id}`, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  const section = page.getByTestId('change-comparison');
  await expect(section.getByRole('heading', { name: 'Comparison run', exact: true })).toBeVisible({ timeout: 30_000 });
  await expect(section.getByTestId('change-comparison-estimate')).toContainText('0.3115');
  await expect(section.getByTestId('change-comparison-candidate')).toHaveCount(5);
  await expect(section.getByTestId('change-comparison-start')).toBeVisible();
  await page.setViewportSize({ width: 1440, height: 900 });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await section.evaluate(element => element.scrollIntoView({ block: 'start' }));
    await captureDecisionSurface(section, testInfo, `change-comparison-plan-desktop-${theme}.png`);
  }
});

test('a prompt change record shows the verdict of the old and the new version per case', async ({ context, page }, testInfo) => {
  await common(context);
  await stub(page, { plan, result });
  await page.goto(`/#/decisions/${record.id}`, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  const section = page.getByTestId('change-comparison');
  await expect(section.getByTestId('change-comparison-summary')).toContainText('New version better', { timeout: 30_000 });
  await expect(section.getByTestId('change-comparison-actual')).toContainText('0.2874');
  const rows = section.getByRole('table', { name: 'Comparison run' }).getByTestId('change-comparison-case');
  await expect(rows).toHaveCount(5);
  await expect(rows.first()).toContainText('3 of 5');
  await expect(rows.first()).toContainText('5 of 5');
  await expect(section.getByRole('heading', { name: 'Run again' })).toBeVisible();

  for (const [size, width] of [['desktop', 1440], ['phone', 390]] as const) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await section.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await section.evaluate(element => element.scrollIntoView({ block: 'start' }));
      // On a phone the shell's status bar covers the lower part of a tall section, so the viewport is captured.
      await captureDecisionSurface(size === 'phone' ? page : section, testInfo, `change-comparison-${size}-${theme}.png`);
    }
  }
});

test('a prompt used only by coding runs says that no comparison is possible', async ({ context, page }) => {
  await common(context);
  await stub(page, { plan: { ...plan, available: false, cases: [], estimatedUsd: 0,
    reason: 'This prompt is used only by coding runs, which keep no stored inputs.' }, result: null });
  await page.goto(`/#/decisions/${record.id}`, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  const section = page.getByTestId('change-comparison');
  await expect(section.getByTestId('change-comparison-unavailable'))
    .toContainText('This prompt is used only by coding runs, which keep no stored inputs.', { timeout: 30_000 });
  await expect(section.getByTestId('change-comparison-start')).toHaveCount(0);
});

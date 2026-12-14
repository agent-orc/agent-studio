import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { api } from '../helpers/api';
import { createJob, getJob, listJobs } from '../helpers/jobs';
import { setTheme, type Theme } from '../helpers/theme';
import { servePrototypes } from '../helpers/concept-card';
import { detailedDecision } from '../fixtures/decision-record';

/**
 * AGT-5028: the hover inspector on the isolated demo stack (`npm run e2e`
 * selects the demo profile for `studio-shell/increment3-*`). Pointing at or
 * focusing the token chip of a Taskboard card, the task detail header usage
 * chip and a run's usage opens a fixed popover with the usage breakdown from
 * the token analysis API; Escape closes it and returns focus to the chip. A
 * decision key in a card brief opens the decision popover. The popover stays
 * inside the viewport at 1440 and 390 px. Captures in both themes at both
 * widths land beside the Increment 2 prototype's inspector from docs/design.
 *
 * The demo scene has card usage but no decision record and no per-run usage,
 * so the spec answers `GET /api/decision-records/<key>` (and `/cost`) with the
 * shared decision fixture and adds the card rollup to the newest run of the
 * runs route. Everything else is the demo backend.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5028'), 'hover-inspector');
const WIDTHS = [1440, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];
const DECISION_ID = 'DEC-DEMO-41';

type DemoJob = Awaited<ReturnType<typeof listJobs>>[number] & {
  key?: string | null;
  mode?: string;
  tokenSummary?: { totalTokens: number } | null;
};

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await stubDecision(page);
});

async function stubDecision(page: Page): Promise<void> {
  const record = { ...detailedDecision, id: DECISION_ID };
  const usage = (tokens: number, listUsd: number, calls: number) => ({ calls, tokens, listUsd, missingUsage: 0, unpricedTokens: 0 });
  await page.route(`**/api/decision-records/${DECISION_ID}`, route =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(record) }));
  await page.route(`**/api/decision-records/${DECISION_ID}/cost`, route =>
    route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        decisionId: DECISION_ID, ledgerAvailable: true,
        making: { total: usage(4_900, 0.033, 3), byDecider: [] },
        waiting: { affectedCards: 1, totalMilliseconds: 2_700_000, cards: [{ card: 'AGT-183', link: '#/tasks/AGT-183', milliseconds: 2_700_000, held: false }] },
        consequences: { total: usage(2_400, 0.018, 1), items: [{ kind: 'card', id: 'AGT-183', link: '#/tasks/AGT-183', usage: usage(2_400, 0.018, 1) }] },
        aftermath: [],
      }),
    }));
}

/**
 * A demo card with recorded tokens, read from the board (the task list route
 * carries no token rollup): its key, id and watch path.
 */
async function usageCard(page: Page): Promise<DemoJob> {
  const viewport = page.viewportSize()!;
  await page.setViewportSize({ width: 1440, height: 900 });
  await openBoard(page);
  const card = page.getByTestId('task-card').filter({ has: page.getByTestId('task-card-token-bubble') }).first();
  await expect(card, 'the demo board has a card with recorded tokens').toBeVisible({ timeout: 30_000 });
  const key = (await card.getByTestId('task-card-key').first().innerText()).match(/[A-Z][A-Z0-9]*-\d+/)?.[0];
  expect(key, 'the card shows its key').toBeTruthy();
  await page.setViewportSize(viewport);
  const job = (await listJobs() as DemoJob[]).find(candidate => candidate.key === key);
  expect(job, `the task list has ${key}`).toBeTruthy();
  return job!;
}

/** Adds the card rollup to the newest run when the demo run carries no usage of its own. */
async function addRunUsage(page: Page, card: DemoJob): Promise<void> {
  const detail = await getJob(card.id, card.watchPath) as DemoJob & { tokenSummary?: unknown };
  const summary = detail.tokenSummary ?? {
    calls: 2, inputTokens: 44_027, outputTokens: 31_208, cacheReadTokens: 2_302_920, cacheCreationTokens: 341_824,
    totalTokens: 2_719_979, lastModel: 'claude-opus-4-8', lastUpdate: null, entries: [
      { ts: '2026-12-13T10:00:00Z', model: 'claude-opus-4-8', inputTokens: 42_827, outputTokens: 30_668, cacheReadTokens: 2_284_920, cacheCreationTokens: 341_824 },
      { ts: '2026-12-13T10:06:00Z', model: 'claude-haiku-4-5', inputTokens: 1_200, outputTokens: 540, cacheReadTokens: 18_000, cacheCreationTokens: 0 },
    ],
  };
  await page.route(new RegExp(`/api/tasks/${card.id}/runs(\\?|$)`), async route => {
    const response = await route.fetch();
    const body = await response.json() as { runs?: { index: number; tokenSummary?: unknown }[] };
    const runs = body.runs ?? [];
    if (runs.length && !runs.some(run => run.tokenSummary)) {
      const newest = runs.reduce((a, b) => (b.index > a.index ? b : a));
      newest.tokenSummary = summary;
    }
    await route.fulfill({ response, json: body });
  });
}

/** A card whose brief names a decision record key. */
async function briefCard(label: string): Promise<string> {
  const watchPaths = await api<{ name: string; path: string }[]>('/api/watch-paths');
  const watchPath = (watchPaths.find(candidate => candidate.name === 'Demo App') ?? watchPaths[0]).path;
  const suffix = `${Date.now().toString(36)}${Math.floor(Math.random() * 1296).toString(36)}`;
  const created = await createJob({
    id: `e2e-hover-inspector-${label}-${suffix}`,
    title: `Retention export follow-up ${suffix}`,
    watchPath,
    targetState: '2-ready',
    fixture: false,
    promptMarkdown: `# Retention export follow-up\n\nImplement the retention window chosen in ${DECISION_ID}. Keep the export format unchanged.\n`,
  });
  await expect.poll(async () => ((await getJob(created.id, watchPath)) as DemoJob).key ?? null, { timeout: 30_000 }).not.toBeNull();
  return ((await getJob(created.id, watchPath)) as DemoJob).key!;
}

const inspector = (page: Page) => page.getByTestId('hover-inspector');

async function settle(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  await page.waitForTimeout(400);
}

async function openBoard(page: Page): Promise<void> {
  await page.goto('/#/board');
  await expect(page.getByTestId('task-card').first()).toBeVisible({ timeout: 30_000 });
}

/** On a phone the board shows one lane at a time; pick the lane of the card. */
async function showLane(page: Page, card: DemoJob): Promise<void> {
  const picker = page.getByTestId('mobile-lane-picker');
  if (await picker.isVisible()) await picker.locator('select').selectOption(card.state);
}

function boardChip(page: Page, card: DemoJob): Locator {
  return page.getByTestId('task-card').filter({ has: page.getByTestId('task-card-key').filter({ hasText: card.key! }) })
    .getByTestId('task-card-token-bubble');
}

/**
 * The open popover lies fully inside the viewport. Content that arrives later
 * (a decision's cost) grows the panel and the position watcher clamps it on
 * the next frame, so the check waits for the settled layout.
 */
async function expectInViewport(page: Page, panel: Locator): Promise<void> {
  const viewport = page.viewportSize()!;
  await expect.poll(async () => {
    const box = await panel.boundingBox();
    if (!box) return 'no layout box';
    const overflow = [
      box.x < 0 && `left ${box.x}`, box.y < 0 && `top ${box.y}`,
      box.x + box.width > viewport.width && `right ${box.x + box.width}`,
      box.y + box.height > viewport.height && `bottom ${box.y + box.height}`,
    ].filter(Boolean);
    return overflow.length ? overflow.join(', ') : 'inside';
  }, { timeout: 5_000 }).toBe('inside');
}

test('a Taskboard token chip opens the card breakdown on hover; Escape closes it and focus returns', async ({ page }) => {
  const card = await usageCard(page);
  await openBoard(page);
  const chip = boardChip(page, card);
  await chip.scrollIntoViewIfNeeded();
  await expect(inspector(page)).toHaveCount(0);

  await chip.hover();
  const panel = inspector(page);
  await expect(panel).toBeVisible();
  await expect(panel).toHaveAttribute('data-inspector-kind', 'card');
  await expect(panel.getByTestId('hover-inspector-total')).toContainText('tok');
  await expect(panel.getByTestId('hover-inspector-kinds')).toBeVisible();
  await expect(panel.getByTestId('hover-inspector-model-row').first()).toBeVisible();
  await expect(panel.getByTestId('hover-inspector-source')).toHaveText('Token analysis of the card', { timeout: 30_000 });
  await expect(panel.getByTestId('hover-inspector-activity')).toContainText('call');
  await expect(chip).toHaveAttribute('aria-expanded', 'true');

  await page.keyboard.press('Escape');
  await expect(panel).toHaveCount(0);
  await expect(chip).toBeFocused();
  await expect(chip).toHaveAttribute('aria-expanded', 'false');

  // Leaving the chip closes a hover-opened popover.
  await page.mouse.move(2, 2);
  await chip.hover();
  await expect(panel).toBeVisible();
  await page.mouse.move(2, 2);
  await expect(panel).toHaveCount(0);
});

test('a Taskboard token chip opens by keyboard focus and closes on Escape', async ({ page }) => {
  const card = await usageCard(page);
  await openBoard(page);
  const chip = boardChip(page, card);
  await chip.focus();
  const panel = inspector(page);
  await expect(panel).toBeVisible();
  await expect(chip).toHaveAttribute('aria-controls', (await panel.getAttribute('id'))!);
  await expect(panel.getByTestId('hover-inspector-total')).toContainText('tok');

  await page.keyboard.press('Escape');
  await expect(panel).toHaveCount(0);
  await expect(chip).toBeFocused();
  // Focus returned by Escape does not reopen it; moving on and back does.
  await page.keyboard.press('Shift+Tab');
  await page.keyboard.press('Tab');
  await expect(panel).toBeVisible();
});

for (const width of WIDTHS) {
  test(`the popover stays inside the viewport at ${width} px`, async ({ page }) => {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    const card = await usageCard(page);
    await openBoard(page);
    await showLane(page, card);
    const chips = page.locator('[data-testid="task-card-token-bubble"]:visible');
    await expect(chips.first()).toBeVisible({ timeout: 30_000 });
    // The right-most and the lowest visible chip are the hardest anchors.
    const boxes = await chips.evaluateAll(elements => elements.map((element, index) => {
      const rect = element.getBoundingClientRect();
      return { index, right: rect.right, bottom: rect.bottom };
    }).filter(rect => rect.bottom > 0 && rect.bottom < window.innerHeight));
    expect(boxes.length).toBeGreaterThan(0);
    const picks = [...new Set([
      boxes.reduce((a, b) => (b.right > a.right ? b : a)).index,
      boxes.reduce((a, b) => (b.bottom > a.bottom ? b : a)).index,
    ])];
    for (const index of picks) {
      await chips.nth(index).focus();
      await expect(inspector(page)).toBeVisible();
      await expect(inspector(page).getByTestId('hover-inspector-total')).toBeVisible();
      await expectInViewport(page, inspector(page));
      await page.keyboard.press('Escape');
      await expect(inspector(page)).toHaveCount(0);
    }
  });
}

test('the task detail header and its run show their own breakdown', async ({ page }) => {
  const card = await usageCard(page);
  await addRunUsage(page, card);
  await page.goto(`/#/tasks/${card.key}/runs`);
  await expect(page.getByTestId('task-header')).toBeVisible({ timeout: 30_000 });

  const header = page.getByTestId('task-header-usage');
  await header.hover();
  const panel = inspector(page);
  await expect(panel).toBeVisible();
  await expect(panel).toHaveAttribute('data-inspector-kind', 'card');
  await expect(panel).toHaveAttribute('aria-label', `Token and cost details of ${card.key}`);
  await expect(panel.getByTestId('hover-inspector-total')).toContainText('tok');
  await page.keyboard.press('Escape');
  await expect(panel).toHaveCount(0);
  await expect(header).toBeFocused();

  await page.getByTestId('prompt-tab-pipeline').click();
  const run = page.getByTestId('overview-run-tokens').first();
  await run.scrollIntoViewIfNeeded();
  await run.focus();
  await expect(panel).toBeVisible();
  await expect(panel).toHaveAttribute('data-inspector-kind', 'run');
  await expect(panel).toHaveAttribute('aria-label', new RegExp(`Token and cost details of ${card.key} · Run #\\d+`));
  await expect(panel.getByTestId('hover-inspector-total')).toContainText('tok');
  await expect(panel.getByTestId('hover-inspector-activity')).toContainText('call');
  await expectInViewport(page, panel);
});

test('a decision key in the brief opens the decision popover with the fields of its record', async ({ page }) => {
  const key = await briefCard('decision');
  await page.goto(`/#/tasks/${key}/brief`);
  await expect(page.getByTestId('task-header')).toBeVisible({ timeout: 30_000 });

  const chip = page.getByTestId('decision-key-chip').filter({ hasText: DECISION_ID });
  await expect(chip).toBeVisible();
  await chip.hover();
  const panel = inspector(page);
  await expect(panel).toBeVisible();
  await expect(panel).toHaveAttribute('data-inspector-kind', 'decision');
  await expect(panel.getByTestId('hover-inspector-decision-question')).toHaveText(detailedDecision.question);
  await expect(panel.getByTestId('hover-inspector-decision-chosen')).toContainText('Keep the existing checklist');
  await expect(panel.getByTestId('hover-inspector-decision-rejected')).toContainText('Add a checklist');
  await expect(panel.getByTestId('hover-inspector-decision-reason')).toContainText('covers frontend changes');
  await expect(panel.getByTestId('hover-inspector-decision-decider')).toContainText('Quality lead');
  await expect(panel.getByTestId('hover-inspector-decision-models')).toHaveCount(0);
  await expect(panel.getByTestId('hover-inspector-decision-versions')).toContainText('Team member prs_quality @ 4');
  await expect(panel.getByTestId('hover-inspector-decision-cost')).toContainText('4.9k tok');
  await expect(panel.getByTestId('hover-inspector-decision-impact')).toContainText('Held 1 card for 45m 0s');
  // The record has no second opinion step, so the popover leaves it out.
  await expect(panel.getByTestId('hover-inspector-decision-second-opinion')).toHaveCount(0);

  await page.keyboard.press('Escape');
  await expect(panel).toHaveCount(0);
  await expect(chip).toBeFocused();
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the inspector in ${theme} at ${width} px beside the prototype`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      const card = await usageCard(page);
      await addRunUsage(page, card);
      const brief = await briefCard(`capture-${theme}-${width}`);

      const capture = async (name: string, anchor: Locator, source?: string) => {
        await anchor.scrollIntoViewIfNeeded();
        await anchor.focus();
        await expect(inspector(page)).toBeVisible();
        await expect(inspector(page)).not.toHaveAttribute('aria-busy', 'true');
        // A decision's cost arrives after its record.
        await expect(inspector(page).getByText('Loading', { exact: true })).toHaveCount(0);
        // A card shows its call rollup at once and the token analysis once it answers.
        if (source) await expect(inspector(page).getByTestId('hover-inspector-source')).toHaveText(source, { timeout: 30_000 });
        await expectInViewport(page, inspector(page));
        await settle(page);
        await page.screenshot({ path: resolve(RESULTS, `${name}-${theme}-${width}.png`) });
        await page.keyboard.press('Escape');
        await expect(inspector(page)).toHaveCount(0);
      };

      await openBoard(page);
      await setTheme(page, theme);
      await showLane(page, card);
      await capture('taskboard-card', boardChip(page, card), 'Token analysis of the card');

      await page.goto(`/#/tasks/${card.key}/runs`);
      await expect(page.getByTestId('task-header')).toBeVisible({ timeout: 30_000 });
      await capture('task-detail-header', page.getByTestId('task-header-usage'), 'Token analysis of the card');
      await page.getByTestId('prompt-tab-pipeline').click();
      await capture('task-detail-run', page.getByTestId('overview-run-tokens').first(), 'Recorded calls of this run');

      await page.goto(`/#/tasks/${brief}/brief`);
      await expect(page.getByTestId('task-header')).toBeVisible({ timeout: 30_000 });
      await capture('task-detail-decision', page.getByTestId('decision-key-chip').first());

      // The Increment 2 prototype's inspector, served from docs/design.
      const { server, url } = await servePrototypes();
      const prototype = await page.context().newPage();
      await prototype.setViewportSize({ width, height });
      for (const [name, hash, selector] of [
        ['prototype-board-token', '#tasks', '[data-hover-tok]'],
        ['prototype-token', '#tasks/AGT-5017', '[data-hover-tok]'],
        ['prototype-decision', '#tasks/AGT-5017', '[data-hover-dec]'],
      ] as const) {
        await prototype.goto(`${url}/prototype-inc2/index.html${hash}`);
        await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
        await prototype.waitForTimeout(300);
        const anchor = prototype.locator(`${selector}:visible`).first();
        if (await anchor.count()) {
          await anchor.scrollIntoViewIfNeeded();
          await anchor.hover();
          await prototype.waitForTimeout(400);
        }
        await prototype.screenshot({ path: resolve(RESULTS, `${name}-${theme}-${width}.png`) });
      }
      await prototype.close();
      server.close();
    });
  }
}

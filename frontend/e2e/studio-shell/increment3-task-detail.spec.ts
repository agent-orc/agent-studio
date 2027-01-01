import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { listJobs } from '../helpers/jobs';
import { openCard, plantConcept } from '../helpers/concept-card';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5021: the task detail in the Increment 3 layout on the isolated demo
 * stack (`npm run e2e` selects the demo profile for this file): the header
 * with key, title, lane pager, lane choice and the lane's primary action, the
 * deck, the four summary tiles, and the panes Brief, Runs, Review, Changes,
 * Relations and Result, each on its own hash route. Old `?view=` addresses
 * open the pane that now shows their content. A coding card and a concept
 * card are captured in both themes at 1440 and 390 px beside the prototype's
 * task detail from docs/design.
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5021'), 'increment3-task-detail');
const PROTOTYPE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'prototype-inc3', 'index.html');
const PANES = ['brief', 'runs', 'review', 'changes', 'relations', 'result'] as const;
const WIDTHS = [1440, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];

/** Every old `?view=<tab>:<inspector>` address and the pane (and tab) it opens now. */
const LEGACY_VIEWS: readonly { view: string; pane: string; tab: string | null }[] = [
  { view: 'overview:protocol', pane: 'brief', tab: 'overview' },
  { view: 'overview:task', pane: 'brief', tab: 'prompt' },
  { view: 'overview:activity', pane: 'runs', tab: null },
  { view: 'description:protocol', pane: 'brief', tab: 'description' },
  { view: 'timeline:activity', pane: 'runs', tab: 'timeline' },
  { view: 'evidence:protocol', pane: 'review', tab: 'evidence' },
  { view: 'code-review:protocol', pane: 'review', tab: 'code-review' },
];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
});

/** The demo scene's coding card waiting in Human review. */
async function codingCard(): Promise<string> {
  const jobs = await listJobs() as (Awaited<ReturnType<typeof listJobs>>[number] & { key?: string | null; mode?: string })[];
  const card = jobs.find(job => job.state === '5-human-review' && job.mode !== 'concept' && job.key);
  expect(card, 'the demo scene has a coding card in Human review').toBeTruthy();
  return card!.key!;
}

async function openTask(page: Page, hash: string): Promise<void> {
  await page.goto(`/${hash}`);
  await expect(page.getByTestId('task-header')).toBeVisible({ timeout: 30_000 });
}

function paneTab(page: Page, pane: string) {
  return page.getByTestId(`task-pane-tab-${pane}`);
}

async function expectPane(page: Page, pane: string): Promise<void> {
  await expect(paneTab(page, pane)).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByTestId('detail-panes')).toHaveAttribute('data-pane', pane);
}

async function settle(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  await page.waitForTimeout(500);
}

test('every pane has its own hash route and the pane tabs write it', async ({ page }) => {
  const key = await codingCard();

  // A card without a pane in its address opens on the pane its lane calls for:
  // Brief, whose Overview holds the acceptance grounds, for Human review.
  await openTask(page, `#/tasks/${key}`);
  await expectPane(page, 'brief');
  expect(new URL(page.url()).hash).toBe(`#/tasks/${key}`);

  for (const pane of PANES) {
    await openTask(page, `#/tasks/${key}/${pane}`);
    await expectPane(page, pane);
    await page.reload();
    await expectPane(page, pane);
  }

  // A pane tab replaces the address without a history entry per tab.
  await openTask(page, `#/tasks/${key}/brief`);
  const length = await page.evaluate(() => history.length);
  for (const pane of PANES) {
    await paneTab(page, pane).click();
    await expectPane(page, pane);
    await expect.poll(() => new URL(page.url()).hash).toBe(`#/tasks/${key}/${pane}`);
  }
  expect(await page.evaluate(() => history.length)).toBe(length);

  // The panes hold the content of the old tabs and inspectors.
  await paneTab(page, 'brief').click();
  for (const tab of ['overview', 'prompt', 'description']) await expect(page.getByTestId(`prompt-tab-${tab}`)).toBeVisible();
  await paneTab(page, 'runs').click();
  for (const tab of ['pipeline', 'timeline']) await expect(page.getByTestId(`prompt-tab-${tab}`)).toBeVisible();
  await expect(page.getByTestId('inspector-tab-activity')).toBeVisible();
  await expect(page.getByTestId('activity-chat-input')).toBeVisible();
  await paneTab(page, 'review').click();
  for (const tab of ['evidence', 'code-review']) await expect(page.getByTestId(`prompt-tab-${tab}`)).toBeVisible();
  await paneTab(page, 'changes').click();
  await expect(page.getByTestId('pane-git')).toBeVisible();
  await paneTab(page, 'relations').click();
  await expect(page.getByTestId('relations-pane')).toBeVisible();
  await paneTab(page, 'result').click();
  await expect(page.getByTestId('inspector-tab-protocol')).toBeVisible();
});

for (const legacy of LEGACY_VIEWS) {
  test(`the old ?view=${legacy.view} address opens the ${legacy.pane} pane`, async ({ page }) => {
    const key = await codingCard();
    await openTask(page, `#/tasks/${key}?view=${encodeURIComponent(legacy.view)}`);
    await expectPane(page, legacy.pane);
    if (legacy.tab) await expect(page.getByTestId(`prompt-tab-${legacy.tab}`)).toHaveAttribute('aria-selected', 'true');
    await expect.poll(() => new URL(page.url()).hash).toBe(`#/tasks/${key}/${legacy.pane}`);
  });
}

test('the header, deck and summary tiles carry the task and open its panes', async ({ page }) => {
  const key = await codingCard();
  await openTask(page, `#/tasks/${key}/brief`);
  const header = page.getByTestId('task-header');
  await expect(header.getByTestId('studio-view-title')).toContainText(key);
  await expect(header.getByTestId('task-header-back')).toBeVisible();
  await expect(header.getByTestId('studio-task-prev')).toBeVisible();
  await expect(header.getByTestId('studio-task-next')).toBeVisible();
  await expect(header.getByTestId('studio-lane-select')).toHaveValue('5-human-review');
  await expect(header.getByTestId('studio-triage-panel')).toBeVisible();
  await expect(header.getByTestId('studio-triage-overflow-btn')).toBeVisible();
  // The shell's view bar gives way to the task header.
  await expect(page.getByTestId('studio-viewbar')).toHaveCount(0);

  const toggle = page.getByTestId('deck-toggle');
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await toggle.click();
  await expect(page.getByTestId('deck-body')).toBeVisible();
  await expect(page.getByTestId('deck-body').getByTestId('chat-compose-model')).toBeVisible();
  await toggle.click();
  await expect(page.getByTestId('deck-body')).toHaveCount(0);

  const tiles = page.getByTestId('task-summary-tiles').getByRole('button');
  await expect(tiles).toHaveCount(4);
  await page.getByTestId('task-summary-tile-pipeline').click();
  await expectPane(page, 'runs');
  await page.getByTestId('task-summary-tile-cost').click();
  await expectPane(page, 'relations');

  await page.getByTestId('deck-cli-log').click();
  await expect(page.getByTestId('log-overlay')).toBeVisible();
});

test('a concept card opens on its Concept pane and has no Changes pane', async ({ page }) => {
  const concept = await plantConcept('inc3-detail');
  await openCard(page, concept, 'light');
  await expectPane(page, 'concept');
  await expect(page.getByTestId('concept-review-tab')).toBeVisible();
  await expect(paneTab(page, 'changes')).toHaveCount(0);
  await expect(page.getByTestId('detail-mode-badge')).toHaveAttribute('data-mode', 'concept');
  for (const pane of ['brief', 'runs', 'review', 'relations', 'result']) {
    await paneTab(page, pane).click();
    await expectPane(page, pane);
  }
  await openTask(page, `#/tasks/${concept.key}/concept`);
  await expectPane(page, 'concept');
});

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures the task detail in ${theme} at ${width} px beside the prototype`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      const key = await codingCard();
      const concept = await plantConcept(`inc3-capture-${theme}-${width}`);

      const capture = async (name: string) => {
        await settle(page);
        await page.screenshot({ path: resolve(RESULTS, `${name}-${theme}-${width}.png`) });
        if (width === 390) {
          // The phone scrolls the detail; the second frame shows the pane itself.
          await page.getByTestId('detail-panes').evaluate(element => element.scrollIntoView({ block: 'start' }));
          await settle(page);
          await page.screenshot({ path: resolve(RESULTS, `${name}-pane-${theme}-${width}.png`) });
        }
      };

      await openTask(page, `#/tasks/${key}/brief`);
      await setTheme(page, theme);
      for (const pane of PANES) {
        await openTask(page, `#/tasks/${key}/${pane}`);
        await expectPane(page, pane);
        await capture(`coding-${pane}`);
      }
      await openTask(page, `#/tasks/${key}/brief`);
      await page.getByTestId('deck-toggle').click();
      await capture('coding-deck-open');

      for (const pane of ['concept', 'brief'] as const) {
        await openTask(page, `#/tasks/${concept.key}/${pane}`);
        await expectPane(page, pane);
        await capture(`concept-${pane}`);
      }

      const prototype = await page.context().newPage();
      await prototype.setViewportSize({ width, height });
      for (const [name, hash] of [['prototype-task-detail', '#tasks/AGT-4966'], ['prototype-task-detail-live', '#tasks/AGT-4778']] as const) {
        await prototype.goto(`${pathToFileURL(PROTOTYPE).href}${hash}`);
        await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
        await prototype.waitForTimeout(300);
        await prototype.screenshot({ path: resolve(RESULTS, `${name}-${theme}-${width}.png`), fullPage: width === 1440 });
      }
      await prototype.close();
    });
  }
}

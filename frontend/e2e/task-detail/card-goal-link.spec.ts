import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect, type Locator, type Page } from '@playwright/test';
import { api } from '../helpers/api';
import { createJob, getJob } from '../helpers/jobs';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/**
 * AGT-5275: a card's direct goal link (AGT-5274 `goal: { key, milestone }` in
 * task.json) shows as key, goal title and milestone in the card detail header,
 * and as the key in the board card's meta line. The key opens the Goals page
 * focused on the goal. A card without a goal shows no goal element.
 * The card and its goal link go through the real backend; the goal list is
 * served by the test so the title does not depend on the stack's goal files.
 */
test.setTimeout(180_000);
test.use({ reducedMotion: 'reduce' });

const evidence = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'card-goal-link');
const GOAL_KEY = 'AGT-G12';
const GOAL_TITLE = 'Every card serves a named undertaking';

interface WatchPath { name: string; path: string }
interface Card { id: string; key: string; title: string; folderPath: string; projectName: string; watchPath: string }

async function plantCard(watchPath: WatchPath, title: string): Promise<Card> {
  // Fixture cards stay off the board read; the board check needs ordinary cards.
  const created = await createJob({ title, watchPath: watchPath.path, targetState: '2-ready', mode: 'coding', fixture: false });
  let info: Awaited<ReturnType<typeof getJob>> | null = null;
  for (let attempt = 0; attempt < 25 && !info; attempt++) {
    info = await getJob(created.id, watchPath.path).catch(() => null);
    if (!info) await new Promise(resolve => setTimeout(resolve, 200));
  }
  expect(info, `the backend indexed ${created.id}`).toBeTruthy();
  const record = info as unknown as { id: string; key?: string | null; folderPath: string; projectName: string };
  return { id: record.id, key: record.key ?? record.id, title, folderPath: record.folderPath,
    projectName: record.projectName, watchPath: watchPath.path };
}

/** Stores the goal link the way AGT-5274 reads it and waits until the card read returns it. */
async function linkGoal(card: Card, goal: { key: string; milestone?: string }): Promise<void> {
  const path = join(card.folderPath, 'task.json');
  const task = JSON.parse(readFileSync(path, 'utf8')) as Record<string, unknown>;
  writeFileSync(path, JSON.stringify({ ...task, goal }, null, 2));
  await expect.poll(async () => (await getJob(card.id, card.watchPath) as unknown as { goal?: { key: string } }).goal?.key,
    { timeout: 30_000, message: 'the card read returns the stored goal link' }).toBe(goal.key);
}

async function openCard(page: Page, card: Card): Promise<Locator> {
  await page.goto(`/#/tasks/${encodeURIComponent(card.key)}`);
  await dismissDevErrorDialog(page);
  const header = page.getByTestId('task-header');
  await expect(header).toContainText(card.title, { timeout: 30_000 });
  return header;
}

async function capture(page: Page, target: Locator, name: string): Promise<void> {
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.mouse.move(0, 0);
    await target.scrollIntoViewIfNeeded();
    await target.screenshot({ path: join(evidence, `${name}-${theme}.png`), animations: 'disabled' });
  }
  await setTheme(page, 'light');
}

async function boardCard(page: Page, card: Card): Promise<Locator> {
  await page.goto('/#/board');
  await dismissDevErrorDialog(page);
  const located = page.getByTestId('task-card').filter({ hasText: card.title });
  await expect(located).toBeVisible({ timeout: 30_000 });
  return located;
}

test('a card shows its goal key, title and milestone, and the key opens the goal', async ({ page }) => {
  mkdirSync(evidence, { recursive: true });
  const errors: string[] = [];
  page.on('pageerror', failure => errors.push(failure.message));

  const [watchPath] = await api<WatchPath[]>('/api/watch-paths');
  expect(watchPath).toBeDefined();
  const stamp = Date.now();
  const linked = await plantCard(watchPath, `Goal link with goal ${stamp}`);
  const plain = await plantCard(watchPath, `Goal link without goal ${stamp}`);
  await linkGoal(linked, { key: GOAL_KEY, milestone: 'M2' });

  await page.route(url => /\/api\/projects\/[^/]+\/goals$/.test(url.pathname), route => route.fulfill({ json: {
    projectName: linked.projectName, folder: 'goals', count: 1, invalid: [],
    items: [{ key: GOAL_KEY, type: 'outcome', title: GOAL_TITLE, state: 'active', owner: 'product-manager', contributors: [],
      measure: null, targetDate: null, health: null, heldAs: null, check: null, threshold: null, consequence: null,
      reviewDate: null, rank: null, hardLimit: false, continuesOutcome: null, history: [], lastStateChange: null,
      documents: [], path: `goals/${GOAL_KEY}.json`, revision: 'e2e' }],
  } }));

  for (const viewport of [{ name: 'desktop', width: 1440, height: 900 }, { name: 'phone', width: 390, height: 844 }]) {
    await page.setViewportSize({ width: viewport.width, height: viewport.height });

    const header = await openCard(page, linked);
    const goal = header.getByTestId('task-goal-link');
    await expect(goal.getByTestId('task-goal-key')).toHaveText(GOAL_KEY);
    await expect(goal.getByTestId('task-goal-title')).toHaveText(GOAL_TITLE);
    await expect(goal.getByTestId('task-goal-milestone')).toContainText('M2');
    await expect(goal.getByRole('link', { name: `Open goal ${GOAL_KEY} on the Goals page` })).toBeVisible();
    expect(await header.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
    await capture(page, header, `detail-${viewport.name}`);

    const unlinked = await openCard(page, plain);
    await expect(unlinked.getByTestId('task-goal-link')).toHaveCount(0);

    const card = await boardCard(page, linked);
    await expect(card.getByTestId('task-card-goal')).toHaveText(GOAL_KEY);
    await expect(page.getByTestId('task-card').filter({ hasText: plain.title }).getByTestId('task-card-goal')).toHaveCount(0);
    await capture(page, card, `board-card-${viewport.name}`);
  }

  await page.setViewportSize({ width: 1440, height: 900 });
  const header = await openCard(page, linked);
  await header.getByTestId('task-goal-key').click();
  await expect(page).toHaveURL(/#\/workspace\/team\/goals%3A[^?]+\?focus=AGT-G12/);

  expect(errors).toEqual([]);
});

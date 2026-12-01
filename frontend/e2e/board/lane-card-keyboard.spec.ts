import { expect, test, type Locator, type Page } from '@playwright/test';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob, moveJob } from '../helpers/jobs';
import type { GroupedJobs } from '../../src/app/models/task.model';
import { setTheme } from '../helpers/theme';

test.use({ actionTimeout: 30_000, navigationTimeout: 60_000 });
test.describe.configure({ timeout: 180_000 });

async function tabTo(page: Page, target: Locator, key = 'Tab') {
  for (let i = 0; i < 150; i++) {
    if (await target.evaluate(element => element === document.activeElement)) return;
    await page.keyboard.press(key);
  }
  await expect(target).toBeFocused();
}

const titlePrefix = 'Review keyboard navigation';
const ids: string[] = [];
let watchPath: string;

test.beforeAll(async () => {
  [{ path: watchPath }] = await api<{ path: string }[]>('/api/watch-paths');
  for (const title of ['Review keyboard navigation on phones', 'Review keyboard navigation on desktops']) {
    const task = await createJob({ watchPath, title, targetState: '5-human-review', requiresIntegration: false, fixture: false });
    ids.push(task.id);
  }
});

test.afterAll(async () => {
  for (const id of ids) await moveJob(id, watchPath, '7-archive');
});

for (const count of [2, 41]) {
  test.describe(`${count}-card review lane`, () => {
    for (const width of [390, 1440]) {
      for (const theme of ['light', 'dark'] as const) {
        test(`opens the second task using keys at ${width}px in ${theme}`, async ({ page, context }, testInfo) => {
          await context.grantPermissions(['clipboard-read', 'clipboard-write']);
          await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
          if (count > 2) {
            // Keep both navigation targets and their details on the real backend.
            await page.route('**/api/v1/studio/board?**', async route => {
              const response = await route.fetch();
              if (response.status() !== 200) return route.fulfill({ response });
              const board: GroupedJobs = await response.json();
              const sample = board.humanReview.find(job => ids.includes(job.id));
              if (!sample) return route.fulfill({ response });
              const extra = Array.from({ length: count - 2 }, (_, i) => {
                const id = `keyboard-sample-${i}`;
                return { ...sample, id, key: null, displayKey: id, taskKey: `${sample.watchPath}::${id}`,
                  title: `${titlePrefix} sample ${i}`, order: 1000 + i };
              });
              await route.fulfill({ response, json: { ...board, humanReview: [...board.humanReview, ...extra] } });
            });
          }
          await page.goto(`/?q=${encodeURIComponent(titlePrefix)}#/board`, { waitUntil: 'domcontentloaded' });
          await setTheme(page, theme);
          if (width === 390) {
            const picker = page.getByRole('combobox', { name: 'Board lane' });
            await tabTo(page, picker);
            await page.keyboard.press('h');
            await expect(picker).toHaveValue('5-human-review');
          }
          const lane = page.getByTestId('lane-5-human-review');
          await expect(lane.getByTestId('lane-count-5-human-review')).toHaveText(String(count));
          await expect(lane.getByTestId('lane-window-before')).toHaveCount(count > 2 ? 1 : 0);
          const cards = lane.getByTestId('task-card');
          const second = cards.nth(1);
          const title = (await second.getByTestId('task-card-title').innerText()).trim();
          expect(title).toMatch(/^Review keyboard navigation on (phones|desktops)$/);
          const copy = second.getByTestId('task-card-key');
          const key = (await copy.innerText()).trim();
          const open = second.getByRole('button', { name: `Open ${key} ${title}`, exact: true });

          await tabTo(page, cards.first().getByTestId('task-card-open'));
          if (count > 2) {
            await page.keyboard.press('ArrowDown');
            await expect(open).toBeFocused();
          }
          await tabTo(page, copy, count > 2 ? 'Shift+Tab' : 'Tab');
          await page.keyboard.press('Space');
          await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe(key);
          await expect(page.getByTestId('studio-board')).toBeVisible();

          await tabTo(page, open);
          await page.keyboard.press('Shift+F10');
          const menu = page.getByRole('menu', { name: 'Task actions' });
          await expect(menu.getByRole('menuitem', { name: `Copy Key (${key})` })).toBeVisible();
          await page.keyboard.press('Escape');
          await expect(open).toBeFocused();
          await expect(open).toBeInViewport();
          await expect(open).toHaveCSS('outline-style', 'solid');
          const file = `card-focus-${count}-${width}-${theme}.png`;
          await page.screenshot({ path: process.env.JOB_RESULTS_DIR ? join(process.env.JOB_RESULTS_DIR, file) : testInfo.outputPath(file) });
          await page.keyboard.press(theme === 'light' ? 'Enter' : 'Space');
          await expect(page).toHaveURL(url => url.hash === `#/tasks/${key}`);
          await expect(page.getByTestId('studio-task')).toContainText(title, { timeout: 30_000 });
        });
      }
    }
  });
}

test('dragging a title starts a card drag and clicking it opens the task', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/?q=${encodeURIComponent(titlePrefix)}#/board`, { waitUntil: 'domcontentloaded' });
  const lane = page.getByTestId('lane-5-human-review');
  const label = 'Review keyboard navigation on phones';
  const card = lane.getByTestId('task-card').filter({ hasText: label });
  const title = card.getByTestId('task-card-open');
  const key = (await card.getByTestId('task-card-key').innerText()).trim();
  const [payload] = await Promise.all([
    page.evaluate(() => new Promise<string>(resolve => {
      document.addEventListener('dragstart', event => resolve(event.dataTransfer?.getData('text/plain') ?? ''), { once: true });
    })),
    title.dragTo(page.getByRole('banner').first()),
  ]);
  expect(JSON.parse(payload)).toMatchObject({ jobId: ids[0], watchPath });
  await expect(page.getByTestId('studio-board')).toBeVisible();
  await title.click();
  await expect(page).toHaveURL(url => url.hash === `#/tasks/${key}`);
  await expect(page.getByTestId('studio-task')).toContainText(label);
});

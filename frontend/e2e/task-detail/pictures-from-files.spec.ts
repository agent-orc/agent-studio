import { test, expect, type Browser, type Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api, BACKEND } from '../helpers/api';
import { createJob, getJob } from '../helpers/jobs';
import { openPane } from '../helpers/task-panes';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5869: the gallery and the Result of a card show the pictures of its `results/` folder. The card, its
 * pictures and `results/picture-pairs.json` are real files that the backend groups and serves.
 */
const THEMES: readonly Theme[] = ['light', 'dark'];

const STATUS = [
  '# Status', '', '- Result: Success', '- Duration: 12 min', '',
  '## Overview',
  '- Problem: The board hid its filter and gave no count per lane.',
  '- Solution: The filter stands in the header and each lane shows its count.', '',
].join('\n');

/** The view the pictures show: a small board in the state before or after the change. */
function boardHtml(stage: 'before' | 'after', theme: Theme): string {
  const [bg, panel, text, line, accent] = theme === 'light'
    ? ['#f8f8f9', '#ffffff', '#2c3444', '#d1d5df', '#b65f44']
    : ['#0f0f1a', '#1e1e2e', '#cdd6f4', '#3b3d54', '#e08263'];
  const after = stage === 'after';
  const lane = (name: string, cards: string[]) => `<section><h2>${name}${after ? ` <b>${cards.length}</b>` : ''}</h2>${
    cards.map(card => `<p>${card}</p>`).join('')}</section>`;
  return `<style>
    body { margin: 0; background: ${bg}; color: ${text}; font: 16px sans-serif; }
    header { display: flex; justify-content: space-between; padding: 16px 24px; background: ${panel}; border-bottom: 1px solid ${line}; }
    header span { padding: 6px 12px; border: 1px solid ${after ? accent : line}; }
    main { display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 16px; padding: 24px; }
    section { padding: 16px; background: ${panel}; border: 1px solid ${line}; }
    h2 { margin: 0 0 12px; font-size: 18px; } b { color: ${accent}; } p { padding: 12px; border: 1px solid ${line}; }
  </style><header><strong>Board</strong><span>${after ? 'Filter: my cards' : 'Menu'}</span></header><main>${
    lane('Ready', ['Rename the export', 'Sort by due date'])}${lane('In progress', ['Import from CSV'])}${
    lane('Review', ['Shorter sign-in', 'New empty state', 'Faster search'])}</main>`;
}

async function writePictures(browser: Browser, folder: string): Promise<void> {
  const results = path.join(folder, 'results', 'board');
  fs.mkdirSync(results, { recursive: true });
  const page = await browser.newPage();
  for (const [width, height] of [[1440, 520], [390, 760]]) {
    await page.setViewportSize({ width, height });
    for (const theme of THEMES) for (const stage of ['before', 'after'] as const) {
      await page.setContent(boardHtml(stage, theme));
      await page.screenshot({ path: path.join(results, `${stage}-${width}-${theme}.png`) });
    }
  }
  await page.close();
}

function pairsFile(): string {
  const marks = (width: number) => [
    { number: 1, rect: width === 1440 ? { x: 87, y: 1, width: 12, height: 12 } : { x: 54, y: 1, width: 45, height: 8 },
      before: 'The filter was hidden in a menu.', after: 'The filter is visible in the header.' },
    { number: 2, rect: width === 1440 ? { x: 2, y: 17, width: 12, height: 10 } : { x: 6, y: 11, width: 50, height: 8 },
      before: 'The lane showed only its name.', after: 'The lane shows how many cards it holds.' },
  ];
  return JSON.stringify({
    pairs: [1440, 390].flatMap(width => THEMES.map(theme => ({
      view: 'Board', width, theme,
      before: `results/board/before-${width}-${theme}.png`, after: `results/board/after-${width}-${theme}.png`,
      marks: marks(width),
    }))),
  });
}

interface Card { id: string; watchPath: string; folder: string }

async function createCard(title: string): Promise<Card> {
  const [{ path: watchPath }] = await api<{ path: string }[]>('/api/watch-paths');
  const { id } = await createJob({ title, watchPath, targetState: '5-human-review', requiresIntegration: false });
  const folder = (await getJob(id, watchPath)).folderPath;
  fs.writeFileSync(path.join(folder, 'status.md'), STATUS);
  return { id, watchPath, folder };
}

async function deleteCard(card: Card): Promise<void> {
  await fetch(`${BACKEND}/api/tasks/${encodeURIComponent(card.id)}?watchPath=${encodeURIComponent(card.watchPath)}`, { method: 'DELETE' });
}

async function open(page: Page, card: Card, theme: Theme, pane: 'overview' | 'pictures'): Promise<void> {
  await page.goto(`/?job=${encodeURIComponent(card.id)}&watchPath=${encodeURIComponent(card.watchPath)}`);
  await setTheme(page, theme);
  await openPane(page, pane);
}

async function shows(page: Page, file: string): Promise<void> {
  const image = page.getByTestId('picture-large').locator('img');
  await expect(image).toHaveAttribute('src', new RegExp(file));
  await expect.poll(() => image.evaluate((item: HTMLImageElement) => item.naturalWidth)).toBeGreaterThan(0);
}

test.describe('The pictures of a card from its files', () => {
  let card: Card;
  test.beforeAll(async ({ browser }) => {
    card = await createCard('Show the board filter in the header');
    await writePictures(browser, card.folder);
    fs.writeFileSync(path.join(card.folder, 'results', 'picture-pairs.json'), pairsFile());
  });
  test.afterAll(() => deleteCard(card));

  for (const width of [1440, 390]) test(`one scene with all variants at ${width} px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await open(page, card, 'light', 'overview');
    await expect(page.getByTestId('card-result-pictures')).toHaveText('1 picture');
    await shows(page, `after-${width}-light`);
    await page.getByTestId('card-result-open').click();
    await expect(page.getByTestId('scene-title')).toHaveText('Board');
    await expect(page.getByTestId('scene-text')).toHaveText('The filter is visible in the header. The lane shows how many cards it holds.');
    await expect(page.getByTestId('picture-seen')).toHaveText('No, nobody has judged it yet');
    for (const stage of ['before', 'after']) for (const theme of THEMES) for (const [device, size] of [['desktop', 1440], ['phone', 390]] as const) {
      for (const choice of [`stage-${stage}`, `theme-${theme}`, `device-${device}`]) await page.getByTestId(`picture-${choice}`).click();
      await shows(page, `${stage}-${size}-${theme}`);
      await expect(page.getByTestId('picture-mark-text')).toHaveCount(2);
    }
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
  });

  test('a card without a picture says so', async ({ page }) => {
    const plain = await createCard('Rename the export');
    try {
      await page.setViewportSize({ width: 1440, height: 900 });
      await open(page, plain, 'light', 'pictures');
      await expect(page.getByTestId('pictures-empty')).toContainText('so it has no pictures.');
    } finally {
      await deleteCard(plain);
    }
  });
});

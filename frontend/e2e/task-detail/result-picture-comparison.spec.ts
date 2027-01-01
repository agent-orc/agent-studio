import { test, expect, type Browser, type Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api, BACKEND } from '../helpers/api';
import { createJob, getJob } from '../helpers/jobs';
import { openPane } from '../helpers/task-panes';
import { setTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5597: the Result of a card starts with the comparison of its before and
 * after pictures. The card, its pictures and `results/picture-pairs.json` are
 * real files that the backend pairs and serves. Review pictures of each mode
 * go to `$JOB_RESULTS_DIR/picture-comparison/`.
 */
const EVIDENCE = path.resolve(process.env['JOB_RESULTS_DIR'] ?? 'test-results', 'picture-comparison');
const THEMES: readonly Theme[] = ['light', 'dark'];
const MODES = ['slider', 'side-by-side', 'one-by-one'] as const;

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

async function openResult(page: Page, card: Card, theme: Theme): Promise<void> {
  await page.goto(`/?job=${encodeURIComponent(card.id)}&watchPath=${encodeURIComponent(card.watchPath)}`);
  await setTheme(page, theme);
  await openPane(page, 'result');
  // The desktop page keeps the full result behind its disclosure; the phone shows it as a pane.
  const disclosure = page.getByTestId('full-result');
  if (await disclosure.count() && await disclosure.getAttribute('aria-expanded') !== 'true') await disclosure.click();
  await expect(page.getByTestId('result-view')).toBeVisible();
}

async function capture(page: Page, name: string): Promise<void> {
  fs.mkdirSync(EVIDENCE, { recursive: true });
  await page.screenshot({ path: path.join(EVIDENCE, `${name}.png`) });
}

async function picturesLoaded(page: Page): Promise<void> {
  await expect.poll(() => page.getByTestId('picture-comparison').locator('img').evaluateAll(images =>
    images.length > 0 && images.every(image => (image as HTMLImageElement).naturalWidth > 0))).toBe(true);
}

async function expectNoSidewaysScroll(page: Page): Promise<void> {
  const overflow = await page.evaluate(() => {
    const view = document.querySelector('[data-testid="picture-comparison"]')!;
    const found: string[] = [];
    for (let node: Element | null = view; node; node = node.parentElement)
      if (node.scrollWidth > node.clientWidth + 1 && getComputedStyle(node).overflowX !== 'visible') found.push(node.className || node.tagName);
    const box = view.getBoundingClientRect();
    if (box.left < 0 || box.right > window.innerWidth) found.push('comparison leaves the window');
    return found;
  });
  expect(overflow).toEqual([]);
}

async function reviewModes(page: Page, card: Card, width: number): Promise<void> {
  for (const theme of THEMES) {
    await openResult(page, card, theme);
    const comparison = page.getByTestId('picture-comparison');
    await comparison.getByTestId('picture-pair-select').selectOption({ label: `Board · ${width} px · ${theme}` });
    for (const mode of MODES) {
      await comparison.getByTestId(`picture-mode-${mode}`).click();
      if (mode === 'one-by-one') await comparison.getByTestId('picture-stage-after').click();
      await picturesLoaded(page);
      await expect(comparison.getByTestId('picture-mark-text')).toHaveCount(2);
      await expectNoSidewaysScroll(page);
      await comparison.scrollIntoViewIfNeeded();
      await capture(page, `${mode}-${width}-${theme}`);
      if (width > 700) continue;
      // On a phone the texts of the marks lie below the first screen.
      await comparison.getByTestId('picture-mark-text').last().scrollIntoViewIfNeeded();
      await capture(page, `${mode}-${width}-${theme}-texts`);
    }
  }
}

test.describe('Before and after pictures in the Result', () => {
  let card: Card;
  test.beforeAll(async ({ browser }) => {
    card = await createCard('Show the board filter in the header');
    await writePictures(browser, card.folder);
    fs.writeFileSync(path.join(card.folder, 'results', 'picture-pairs.json'), pairsFile());
  });
  test.afterAll(() => deleteCard(card));

  test('each mode at 1440 px, with mouse and arrow keys', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await openResult(page, card, 'light');
    const slider = page.getByTestId('picture-slider');
    await picturesLoaded(page);
    await slider.scrollIntoViewIfNeeded();
    const box = (await slider.boundingBox())!;
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width / 4, box.y + box.height / 2, { steps: 4 });
    await page.mouse.up();
    await expect(slider).toHaveAttribute('aria-valuenow', /^2[456]$/);
    const position = Number(await slider.getAttribute('aria-valuenow'));
    await expect(slider).toBeFocused();
    const address = page.url();
    await page.keyboard.press('ArrowRight');
    await expect(slider).toHaveAttribute('aria-valuenow', String(position + 2));
    expect(page.url()).toBe(address);

    await page.getByTestId('picture-mode-side-by-side').click();
    const frames = page.getByTestId('picture-side-by-side').locator('figure');
    const [before, after] = [(await frames.nth(0).boundingBox())!, (await frames.nth(1).boundingBox())!];
    expect(after.x).toBeGreaterThan(before.x + before.width);
    await reviewModes(page, card, 1440);
  });

  test.describe('on a phone', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true });

    test('each mode at 390 px, with touch', async ({ page }) => {
      // A touch phone opens the phone view unless the person chose the full Studio.
      await page.addInitScript(() => localStorage.setItem('atp.studio.mobile.full-studio', '1'));
      await openResult(page, card, 'light');
      const slider = page.getByTestId('picture-slider');
      await picturesLoaded(page);
      await slider.scrollIntoViewIfNeeded();
      const box = (await slider.boundingBox())!;
      const session = await page.context().newCDPSession(page);
      const touch = (type: string, share?: number) => session.send('Input.dispatchTouchEvent', {
        type: type as 'touchStart',
        touchPoints: share === undefined ? [] : [{ x: box.x + box.width * share, y: box.y + 40 }],
      });
      await touch('touchStart', 0.5);
      for (const share of [0.55, 0.65, 0.75]) await touch('touchMove', share);
      await touch('touchEnd');
      await expect(slider).toHaveAttribute('aria-valuenow', /^7[456]$/);

      await page.getByTestId('picture-mode-side-by-side').click();
      const frames = page.getByTestId('picture-side-by-side').locator('figure');
      const [before, after] = [(await frames.nth(0).boundingBox())!, (await frames.nth(1).boundingBox())!];
      expect(after.y).toBeGreaterThan(before.y + before.height);
      await reviewModes(page, card, 390);
    });
  });

  test('a card without a pair looks as before', async ({ page }) => {
    const plain = await createCard('Rename the export');
    try {
      await page.setViewportSize({ width: 1440, height: 900 });
      for (const theme of THEMES) {
        const answered = page.waitForResponse(response => response.url().includes('/picture-pairs'));
        await openResult(page, plain, theme);
        expect(await (await answered).json()).toMatchObject({ pairs: [] });
        await expect(page.getByTestId('result-overview')).toBeVisible();
        await expect(page.getByTestId('picture-comparison')).toHaveCount(0);
        await page.getByTestId('result-overview').scrollIntoViewIfNeeded();
        await capture(page, `no-pair-1440-${theme}`);
      }
    } finally {
      await deleteCard(plain);
    }
  });
});

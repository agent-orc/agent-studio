import { expect, test, type Page } from '@playwright/test';
import {
  BOARD_FILE, BOARD_LINES, CODE_CARD, COMMITS, FILES, LARGE_FILE, TOO_LARGE_FILE, installCodeCard, type CodeCardOptions,
} from '../helpers/code-tab-fixture';
import { structureFixture } from '../helpers/code-structure-fixture';

/** AGT-5861: the Code tab as a code browser. */

const code = (file: string, query = ''): string =>
  `/#/tasks/${CODE_CARD}/code/files/${file.split('/').map(encodeURIComponent).join('/')}${query}`;
const line = (page: Page, number: number) =>
  page.getByTestId('code-line').filter({ has: page.locator('.line__number', { hasText: new RegExp(`^${number}$`) }) });

async function open(page: Page, address = `/#/tasks/${CODE_CARD}/code`, options: CodeCardOptions = {}): Promise<void> {
  await installCodeCard(page, options);
  await page.goto(address);
  await expect(page.getByTestId('code-view-files')).toBeVisible({ timeout: 20_000 });
}

/** Files above the open one, so its row starts far below the visible part of the tree. */
const MANY_FILES = [...Array.from({ length: 60 }, (_, index) => (
  { status: 'M', path: `backend/Features/Area${index}/Entry${index}.cs`, added: 1, removed: 0 })), ...FILES];

/** How far the row of the open file is from the upper and lower edge of the tree. Negative: outside. */
const openRowRoom = (page: Page): Promise<number> => page.getByTestId('git-files').evaluate(tree => {
  const row = tree.querySelector('[aria-selected="true"]')!.getBoundingClientRect();
  const { top, bottom } = tree.getBoundingClientRect();
  return Math.round(Math.min(row.top - top, bottom - row.bottom));
});

test.describe('Code tab', () => {
  test.use({ serviceWorkers: 'block', viewport: { width: 1440, height: 900 } });

  test('find a file, show the whole file, select a line, and get it back after a reload', async ({ page }) => {
    await open(page);
    await expect(page.getByTestId('code-view-files')).toHaveText(`Files ${FILES.length}`);
    await expect(page.getByTestId('code-view-commits')).toHaveText('Commits 3');
    // The changed source file with the most added lines opens first.
    await expect(page.getByTestId('code-file-name')).toContainText('board-column.ts');

    const search = page.getByTestId('code-search');
    await search.pressSequentially('lane order');
    await expect(search).toBeFocused();
    await expect(page.getByTestId('git-tree-file')).toHaveCount(1);
    await expect(page.getByTestId('git-tree-file')).toContainText('moved');
    await search.fill('board-column.ts');
    await page.getByTestId('git-tree-file').click();
    await page.getByTestId('code-mode-whole').click();
    await line(page, 20).click();
    await expect(page).toHaveURL(new RegExp(`/code/files/${BOARD_FILE}\\?line=20&show=whole$`));

    await page.reload();
    await expect(page.getByTestId('code-file-name')).toContainText('board-column.ts');
    await expect(page.getByTestId('code-mode-whole')).toHaveAttribute('aria-pressed', 'true');
    await expect(line(page, 20)).toHaveAttribute('aria-selected', 'true');
    await expect(line(page, 20)).toContainText('limitOf');
    await expect(page.getByTestId('code-selected-line')).toContainText('Line 20');
  });

  test('a line outside the changed parts opens in the whole file', async ({ page }) => {
    await open(page, code(BOARD_FILE, '?line=150'));
    await expect(line(page, 150)).toHaveAttribute('aria-selected', 'true');
    await expect(line(page, 150)).toBeInViewport();
    await expect(page.getByTestId('code-mode-whole')).toHaveAttribute('aria-pressed', 'true');
  });

  test('changes carry numbers, signs and the left out parts', async ({ page }) => {
    await open(page);
    const gaps = page.getByTestId('code-gap');
    await expect(gaps.first()).toContainText('12 unchanged lines');
    await expect(gaps.first()).toContainText('export class BoardColumnComponent {');
    await expect(gaps.nth(1)).toContainText('182 unchanged lines');
    await expect(line(page, 20)).toContainText('+');
    await expect(page.getByTestId('code-line').filter({ hasText: 'index === 0' })).toContainText('−');
    await expect(page.locator('.line__text .hljs-keyword').first()).toBeVisible();
    await expect(page.getByTestId('code-coverage')).toHaveText('99 % of 148 lines have a test');
    await expect(page.getByTestId('code-changes')).toHaveText('1 change in 60 days');
    await expect(page.getByTestId('code-used-by')).toHaveText('used by 7 files');
    await page.getByTestId('code-used-by').hover();
    await expect(page.getByText('Measured on commit 9f8e7d6c5b')).toBeVisible();
  });

  test('new, deleted, moved, binary and too large files say what they are', async ({ page }) => {
    await open(page, code('frontend/src/app/features/board/lane-limit/lane-limit.ts'));
    await expect(page.getByTestId('code-mark')).toHaveText('new');
    await expect(page.getByTestId('code-line')).toHaveCount(16);
    await expect(page.getByTestId('code-mode-whole')).toHaveCount(0);
    // This file was not measured, so nothing about it is claimed.
    await expect(page.getByTestId('code-coverage')).toHaveCount(0);
    await expect(page.getByTestId('code-changes')).toHaveCount(0);

    const file = (path: string) => page.locator(`[data-testid="git-tree-file"][data-path="${path}"]`);
    await file('frontend/src/app/features/board/legacy-column.ts').click();
    await expect(page.getByTestId('code-mark')).toHaveText('deleted');
    await expect(page.getByTestId('code-line')).toHaveCount(6);
    await expect(page.getByTestId('code-mode-changes')).toHaveCount(0);

    await file('frontend/src/app/services/lane-order.service.ts').click();
    await expect(page.getByTestId('code-mark')).toHaveText('moved from frontend/src/app/features/board/lane-order.ts');

    await file('docs/guides/board-column.png').click();
    await expect(page.getByTestId('code-reason')).toContainText('This is a binary file, so there is no text to show.');

    await file(TOO_LARGE_FILE).click();
    await expect(page.getByTestId('code-gap').last()).toContainText('The rest of this diff is not shown because it is over the size limit.');
    await page.getByTestId('code-mode-whole').click();
    await expect(page.getByTestId('code-reason')).toContainText('File content exceeds the history limit.');

    await file('docs/guides/board.md').click();
    await page.getByTestId('code-mode-preview').click();
    await expect(page.getByTestId('git-preview-markdown').getByRole('heading', { name: 'The board' })).toBeVisible();
  });

  test('a file of 5,000 lines opens in under a second and keeps few lines in the page', async ({ page }) => {
    await open(page);
    await page.evaluate(() => {
      const tasks: number[] = [];
      new PerformanceObserver(list => tasks.push(...list.getEntries().map(entry => entry.duration))).observe({ entryTypes: ['longtask'] });
      (window as unknown as { longTasks: number[] }).longTasks = tasks;
    });
    await page.locator(`[data-testid="git-tree-file"][data-path="${LARGE_FILE}"]`).click();
    await expect(page.getByTestId('code-file-name')).toContainText('LaneCatalogue.cs');
    const whole = page.getByTestId('code-mode-whole');
    await expect(whole).toBeVisible();
    const opened = await page.evaluate(() => new Promise<number>(resolve => {
      const start = performance.now();
      document.querySelector<HTMLElement>('[data-testid="code-mode-whole"]')!.click();
      const look = (): void => {
        const first = document.querySelector('[data-testid="code-line"] .line__number');
        if (first?.textContent === '1') resolve(performance.now() - start);
        else requestAnimationFrame(look);
      };
      requestAnimationFrame(look);
    }));
    test.info().annotations.push({ type: 'first lines', description: `${Math.round(opened)} ms` });
    expect(opened).toBeLessThan(1000);
    expect(await page.getByTestId('code-line').count()).toBeLessThan(400);

    const lines = page.getByTestId('code-lines');
    await lines.evaluate(element => { element.scrollTop = element.scrollHeight / 2; });
    await expect(page.getByTestId('code-line').first()).not.toContainText('Lane1 ');
    await lines.focus();
    await page.keyboard.press('End');
    await expect(line(page, 5000)).toBeInViewport();
    expect(await page.getByTestId('code-line').count()).toBeLessThan(400);
    const longTasks = await page.evaluate(() => (window as unknown as { longTasks: number[] }).longTasks);
    test.info().annotations.push({ type: 'long tasks', description: longTasks.map(Math.round).join(', ') || 'none' });
    expect(Math.max(0, ...longTasks)).toBeLessThan(200);
  });

  test('works with the keyboard alone', async ({ page }) => {
    await open(page);
    await page.getByTestId('code-search').focus();
    await page.keyboard.type('limits');
    await page.keyboard.press('ArrowDown');
    await expect(page.getByTestId('git-tree-folder').first()).toBeFocused();
    await page.keyboard.press('End');
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('code-file-name')).toContainText('LaneLimits.cs');
    await page.getByTestId('code-search').focus();
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('code-search')).toHaveValue('');

    await page.getByTestId('code-next').focus();
    await page.keyboard.press('Enter');
    await page.getByTestId('code-previous').focus();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('code-file-name')).toContainText('LaneLimits.cs');

    await page.getByTestId('code-lines').focus();
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(/LaneLimits\.cs\?line=3$/);
    await expect(page.getByTestId('code-view-files')).toBeVisible();
  });

  test('a question about a line names it and leaves a mark on it', async ({ page }) => {
    const sent: { text?: string; navigationContext?: { affectedComponent?: string } }[] = [];
    await open(page, undefined, { onChat: body => sent.push(body as typeof sent[number]) });
    await line(page, 20).click();
    await page.getByTestId('code-ask').click();
    await page.getByTestId('chat-input').fill('Why can the limit be missing?');
    await page.getByTestId('chat-send').click();
    await expect.poll(() => sent.length).toBe(1);
    expect(sent[0].navigationContext?.affectedComponent).toBe(`${BOARD_FILE} line 20 (commit ${COMMITS[2].sha.slice(0, 10)})`);
    await expect(line(page, 20).getByTestId('code-line-question')).toContainText('Why can the limit be missing?');
  });

  test('commits name what they are, and one opens its files', async ({ page }) => {
    await open(page, `/#/tasks/${CODE_CARD}/code/commits`, { repaired: true });
    await expect(page.getByTestId('code-landed')).toHaveText('On develop through FIX-5631');
    const rows = page.getByTestId('code-commit-row');
    await expect(rows).toHaveCount(4);
    await expect(rows.nth(0)).toContainText('Repaired');
    await expect(rows.nth(1)).toContainText('Built by the agent');
    await expect(rows.nth(2)).toContainText('Joined with develop');
    await expect(rows.nth(2)).toContainText('+18,240 −7,311');
    await expect(page.getByText('also counts the files of the other cards')).toBeVisible();
    await rows.nth(1).getByRole('button').click();
    await expect(page.getByTestId('code-commit-note')).toContainText('Files of commit c3d4e5f');
    await expect(page.getByTestId('git-tree-file')).toHaveCount(4);
    // The switch and the sum stay those of the card.
    await expect(page.getByTestId('code-view-files')).toHaveText(`Files ${FILES.length}`);
    await page.getByTestId('code-show-all').click();
    await expect(page.getByTestId('code-commit-note')).toHaveCount(0);
  });

  test('a reloaded address with a commit keeps the count and the sums of the card', async ({ page }) => {
    await open(page, `/#/tasks/${CODE_CARD}/code/files?commit=${COMMITS[0].sha}`);
    const sums = `+${FILES.reduce((sum, file) => sum + file.added, 0).toLocaleString('en-US')}`;
    for (const reload of [false, true]) {
      if (reload) await page.reload();
      await expect(page.getByTestId('code-commit-note')).toContainText(`Files of commit ${COMMITS[0].shortSha}`);
      await expect(page.getByTestId('git-tree-file')).toHaveCount(4);
      await expect(page.getByTestId('code-view-files')).toHaveText(`Files ${FILES.length}`);
      await expect(page.getByTestId('code-sums')).toContainText(sums);
    }
  });

  test('the list and the code scroll on their own and the page does not', async ({ page }) => {
    await open(page, code(BOARD_FILE, '?show=whole'));
    await expect(line(page, 1)).toBeVisible();
    await page.getByTestId('code-lines').evaluate(element => { element.scrollTop = 3000; });
    const content = page.getByTestId('detail-panes');
    const fits = await content.evaluate(element => element.scrollHeight <= element.clientHeight + 1);
    expect(fits).toBe(true);
    await expect(page.getByTestId('code-search')).toBeInViewport();
    await expect(page.getByTestId('task-pane-tab-code')).toBeInViewport();
  });

  for (const [name, address] of [['opened by itself', undefined], ['of the address', code(BOARD_FILE)]] as const) {
    test(`the row of the file ${name} is in view, also when the panel gets lower, and only the tree scrolls`, async ({ page }) => {
      await page.setViewportSize({ width: 1440, height: 600 });
      await open(page, address, { files: MANY_FILES });
      await expect(page.getByTestId('code-file-name')).toContainText('board-column.ts');
      await expect.poll(() => openRowRoom(page)).toBeGreaterThanOrEqual(0);
      // The panel is higher than the room below the tabs, so the page could scroll too.
      const scrolled = await page.getByTestId('git-files').evaluate(tree => {
        const moved: string[] = [];
        for (let box = tree.parentElement; box; box = box.parentElement) if (box.scrollTop) moved.push(box.className);
        return { tree: tree.scrollTop, moved };
      });
      expect(scrolled.tree).toBeGreaterThan(0);
      expect(scrolled.moved).toEqual([]);

      await page.setViewportSize({ width: 1440, height: 1000 });
      await expect.poll(() => openRowRoom(page)).toBeGreaterThanOrEqual(0);
      await page.setViewportSize({ width: 1440, height: 700 });
      await expect.poll(() => openRowRoom(page)).toBeGreaterThanOrEqual(0);

      // Who scrolled away from the file stays there.
      const tree = page.getByTestId('git-files');
      await tree.evaluate(element => { element.scrollTop = 0; });
      await page.setViewportSize({ width: 1440, height: 800 });
      await expect.poll(() => tree.evaluate(element => element.scrollTop)).toBe(0);
    });
  }

  test('the chat names a file only after the person chose it, also after a reload', async ({ page }) => {
    await open(page, `/#/tasks/${CODE_CARD}/code/structure`, structureFixture(6));
    await page.getByRole('button', { name: /^Git, Server, 6 files/ }).click();
    await expect(page.getByTestId('code-file-name')).toContainText('GitCard.cs');
    await expect(page).toHaveURL(/GitCard\.cs/);
    const about = page.locator('.ask__chip-text');
    await expect(about).toHaveText('About Code');
    await page.reload();
    await expect(page.getByTestId('code-file-name')).toContainText('GitCard.cs', { timeout: 20_000 });
    await expect(about).toHaveText('About Code');
    await page.getByTestId('git-tree-file').filter({ hasText: 'GitList.cs' }).click();
    await expect(about).toHaveText('About GitList.cs');
    await page.getByTestId('code-mode-whole').click();
    await expect(page).toHaveURL(/show=whole/);
    await expect(about).toHaveText('About GitList.cs');
  });

  test('the list and the file fill the window, and Escape takes that back', async ({ page }) => {
    await open(page);
    const panel = page.getByTestId('code-panel');
    const before = (await panel.boundingBox())!;
    await page.getByTestId('git-diff-maximize').click();
    await expect.poll(() => panel.boundingBox()).toEqual({ x: 0, y: 0, ...page.viewportSize()! });
    await expect(page.getByTestId('git-files')).toBeInViewport();
    await page.getByTestId('code-list-toggle').click();
    await expect(page.getByTestId('git-files')).toHaveCount(0);
    await page.keyboard.press('Escape');
    await expect.poll(() => panel.boundingBox()).toEqual(before);
  });

  test.describe('on a phone', () => {
    test.use({ viewport: { width: 390, height: 844 } });

    test('the list starts closed and opens above the code', async ({ page }) => {
      await open(page, code(BOARD_FILE));
      await expect(page.getByTestId('code-file-name')).toContainText('board-column.ts');
      await expect(page.getByTestId('git-files')).toHaveCount(0);
      const changes = (await page.getByTestId('code-changes').boundingBox())!;
      const usedBy = (await page.getByTestId('code-used-by').boundingBox())!;
      expect(usedBy.y).toBeGreaterThanOrEqual(changes.y + changes.height);
      await page.getByTestId('code-list-toggle').click();
      const list = (await page.getByTestId('git-files').boundingBox())!;
      const lines = (await page.getByTestId('code-lines').boundingBox())!;
      expect(list.y + list.height).toBeLessThanOrEqual(lines.y);
      expect(list.height).toBeGreaterThan(200);
      await page.getByTestId('git-tree-file').filter({ hasText: 'board-column.html' }).click();
      await expect(page.getByTestId('git-files')).toHaveCount(0);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      await page.getByTestId('code-view-commits').click();
      await expect(page.getByTestId('code-commit-row')).toHaveCount(3);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    });
  });
});

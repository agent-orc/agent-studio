import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { TASK_REF } from '../helpers/delivery-tab-fixture';
import { connections, mockRelatedTab, sides } from '../helpers/related-tab-fixture';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/** AGT-5868: the Related tab of the card page. Fully mocked, no backend. */
test.use({ timezoneId: 'UTC', reducedMotion: 'reduce' });
const evidence = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'related');

async function open(page: Page, width: number, data = connections()): Promise<void> {
  await mockRelatedTab(page, data);
  await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
  await page.goto(`/#/tasks/${TASK_REF}/related`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('connections')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByText('Unexpected application error')).toHaveCount(0);
}

/** A picture of the whole tab: the window grows until the panel has nothing left to scroll. */
async function captureAll(page: Page, name: string): Promise<void> {
  mkdirSync(evidence, { recursive: true });
  await page.waitForLoadState('networkidle');
  const size = page.viewportSize()!;
  // On a phone the panel gets only a part of the window, so one step is not enough.
  for (let step = 0; step < 12; step++) {
    const rest = await page.getByTestId('detail-panes').evaluate(panel => Math.max(0, ...[panel, ...panel.querySelectorAll('*')]
      .filter(element => ['auto', 'scroll'].includes(getComputedStyle(element).overflowY)).map(element => element.scrollHeight - element.clientHeight)));
    if (rest < 2) break;
    await page.setViewportSize({ width: size.width, height: page.viewportSize()!.height + rest });
  }
  await page.screenshot({ path: join(evidence, `${name}.png`), animations: 'disabled' });
  await page.setViewportSize(size);
}

for (const [width, theme] of [[1440, 'light'], [390, 'light'], [1440, 'dark'], [390, 'dark']] as const) {
  test(`draws the connections at ${width} px in ${theme}`, async ({ page }) => {
    await open(page, width);
    await setTheme(page, theme);
    await expect(page.getByTestId('connections-needed').getByTestId('connections-card')).toHaveCount(2);
    await expect(page.getByTestId('connections-builds').getByTestId('connections-card')).toHaveCount(4);
    await expect(page.getByTestId('connections-builds').getByTestId('connections-more')).toHaveText(/^\s*3 more/);
    await expect(page.getByTestId('connections-repair-label')).toHaveText('Brought it to develop');
    await expect(page.getByTestId('connections-hidden')).toHaveText('1 card you may not read is left out');
    await expect(page.getByTestId('belongs-to-goal')).toContainText('A run survives every restart');
    await expect(page.getByTestId('belongs-to-concept')).toBeVisible();
    await expect(page.getByTestId('technical-type')).toContainText('feature, coding');
    await expect(page.getByTestId('technical-branch')).toContainText('task/agt-7010-delivery');
    await captureAll(page, `after-${width}-${theme}`);
    const references = page.getByTestId('relations-pane');
    await references.evaluate(panel => panel.scrollIntoView({ block: 'start' }));
    await expect(references).toBeInViewport();
    // The number counts the chips of every row, and the chips share one shape inside the panel.
    const chips = references.locator('[data-testid^="reference-chip-"], [data-testid^="blocking-chip-"], [data-testid^="linked-by-"]');
    await expect(chips).toHaveCount(2 + 7 + 3);
    await expect(references.getByTestId('references-count')).toHaveText('12');
    // No reference of this card names AGT-6850: only its own raisedFollowUps links the two.
    await expect(references.getByTestId('linked-by-AGT-6850')).toContainText('This card follows it');
    const shapes = await chips.evaluateAll(items => items.map(item => {
      const link = item.querySelector('a, button')!;
      return `${getComputedStyle(item).borderRadius} ${getComputedStyle(link).textDecorationLine}`;
    }));
    expect([...new Set(shapes)]).toEqual(['4px none']);
    const [inner, right] = await references.evaluate(panel => [panel.getBoundingClientRect().right - parseFloat(getComputedStyle(panel).paddingRight),
      Math.max(...[...panel.querySelectorAll('[data-testid^="blocking-chip-"]')].map(chip => chip.getBoundingClientRect().right))]);
    expect(right).toBeLessThanOrEqual(inner);
    await page.screenshot({ path: join(evidence, `references-after-${width}-${theme}.png`), animations: 'disabled' });

    // The number of files is in view at every width.
    const numbers = await page.getByTestId('same-files-count').first().boundingBox();
    expect(numbers!.x + numbers!.width).toBeLessThanOrEqual(width);

    // Panels share their edges, and the page never scrolls sideways.
    const boxes = await page.getByTestId('detail-panes').locator('.delivery-panel, .td-relations, .td-deck, .td-skills').evaluateAll(panels => panels.map(panel => {
      const box = panel.getBoundingClientRect();
      return [box.left, box.right, box.top, box.bottom];
    }));
    expect(boxes).toHaveLength(7);
    for (const box of boxes) expect(box.slice(0, 2)).toEqual(boxes[0].slice(0, 2));
    boxes.slice(1).forEach((box, index) => expect(Math.round(box[2] - boxes[index][3])).toBe(16));
    expect(await page.getByTestId('detail-panes').evaluate(panel => panel.scrollWidth - panel.clientWidth)).toBeLessThanOrEqual(0);
  });
}

test('the drawing and the table count the same cards', async ({ page }) => {
  await open(page, 1440);
  await expect(page.getByTestId('same-files-column')).toHaveText('Files in the same merge stop');
  await expect(page.getByTestId('same-files-row')).toHaveCount(6);
  await page.getByTestId('same-files-all').click();
  const rows = page.getByTestId('same-files-row');
  await expect(rows).toHaveCount(14);
  const total = await rows.count();
  await expect(page.getByRole('heading', { name: /^Changed the same files at the same time/ })).toHaveText(`Changed the same files at the same time, 4 of ${total}`);
  await expect(rows.last().getByTestId('same-files-count')).toHaveText('–');
  const drawn = await page.getByTestId('connections-files').getByTestId('connections-card').evaluateAll(links => links.map(link => link.getAttribute('href')));
  const listed = await rows.getByRole('link').evaluateAll(links => links.slice(0, 4).map(link => link.getAttribute('href')));
  expect(drawn).toEqual(listed);
});

for (const width of [1440, 820, 390] as const) {
  for (const count of [0, 1, 4, 12]) {
    test(`draws ${count} cards on each side at ${width} px without overlap`, async ({ page }) => {
      await open(page, width, sides(count));
      const map = page.getByTestId('connections');
      await expect(map.getByTestId('connections-needed').getByTestId('connections-card')).toHaveCount(Math.min(count, 4));
      if (count === 0) {
        await expect(page.getByTestId('connections-empty')).toHaveText('No other card is connected with this one.');
        return;
      }
      const found = await map.evaluate(panel => {
        type Part = { name: string; left: number; right: number; top: number; bottom: number };
        const part = (name: string, box: { left: number; right: number; top: number; bottom: number }): Part =>
          ({ name, left: box.left, right: box.right, top: box.top, bottom: box.bottom });
        const boxes = [...panel.querySelectorAll<HTMLElement>('[data-map-box]')].map(box => part(box.textContent!.trim().slice(0, 12), box.getBoundingClientRect()));
        const texts = [...panel.querySelectorAll<HTMLElement>('h3, [data-map-text]')].map(text => {
          const range = document.createRange(); range.selectNodeContents(text);
          return part(text.textContent!.trim(), range.getBoundingClientRect());
        });
        // The lines and arrow heads are positioned pseudo elements of the list items and of this card.
        const lines = [...panel.querySelectorAll<HTMLElement>('.link, .self, .self__card, .side--builds .box')].flatMap(host => ['::before', '::after'].flatMap(pseudo => {
          const style = getComputedStyle(host, pseudo);
          if (style.content === 'none' || style.position !== 'absolute') return [];
          const at = host.getBoundingClientRect();
          const border = parseFloat(getComputedStyle(host).borderLeftWidth);
          const left = at.left + border + parseFloat(style.left), top = at.top + border + parseFloat(style.top);
          return [part(`line ${pseudo} ${host.className} ${host.textContent!.trim().slice(0, 9)}`, { left, right: left + parseFloat(style.width), top, bottom: top + parseFloat(style.height) })];
        }));
        const touch = (a: Part, b: Part) => a.left < b.right - 1.5 && b.left < a.right - 1.5 && a.top < b.bottom - 1.5 && b.top < a.bottom - 1.5;
        const pairs = (some: Part[], other: Part[]) => some.flatMap(a => other.filter(b => a !== b && touch(a, b)).map(b => `${a.name} / ${b.name}`));
        const outer = panel.getBoundingClientRect();
        return { lines: lines.length, overlaps: [...pairs(boxes, boxes), ...pairs(texts, texts), ...pairs(texts, boxes), ...pairs(lines, boxes), ...pairs(lines, texts)],
          outside: [...boxes, ...texts, ...lines].filter(item => item.left < outer.left || item.right > outer.right).map(item => item.name),
          cut: [...panel.querySelectorAll<HTMLElement>('.box__key')].filter(key => key.scrollWidth > key.clientWidth).length };
      });
      expect(found).toEqual({ lines: expect.any(Number), overlaps: [], outside: [], cut: 0 });
      if (width === 390) expect(found.lines).toBe(0);
      else expect(found.lines).toBeGreaterThan(count);
      await page.setViewportSize({ width, height: 4000 });
      mkdirSync(evidence, { recursive: true });
      await map.screenshot({ path: join(evidence, `map-${count}-cards-${width}.png`), animations: 'disabled' });
    });
  }
}

test('the keyboard reaches each card of the drawing and opens it', async ({ page }) => {
  await open(page, 1440);
  const boxes = page.getByTestId('connections-map').locator('a, button');
  const count = await boxes.count();
  expect(count).toBe(2 + 5 + 1 + 2 + 4);
  await boxes.first().focus();
  for (let index = 0; index < count; index++) {
    await expect(boxes.nth(index)).toBeFocused();
    if (index < count - 1) await page.keyboard.press('Tab');
  }
  for (let index = 0; index < count; index++) {
    const link = boxes.nth(index);
    const href = await link.getAttribute('href');
    if (!href) continue;
    await link.focus();
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(new RegExp(`${href.replace('/', '\\/')}(\\/|$)`));
    await page.goBack();
    await expect(page.getByTestId('connections-map')).toBeVisible();
  }
});

test('the box with more cards opens the list of all relations', async ({ page }) => {
  await open(page, 1440);
  await page.getByTestId('connections-more').click();
  await expect(page.getByTestId('relations-pane')).toBeFocused();
  await expect(page.getByTestId('relations-pane')).toBeInViewport();
  await expect(page.getByTestId('references-row-blocking').getByRole('button')).toHaveCount(7);
});

test('adding and removing a relation updates the drawing without a reload', async ({ page }) => {
  await open(page, 1440);
  await page.evaluate(() => { (window as unknown as { kept: boolean }).kept = true; });
  const needed = page.getByTestId('connections-needed').getByTestId('connections-card');
  await page.getByTestId('references-add-toggle').click();
  await page.getByTestId('reference-add-dependsOn').fill('AGT-6950');
  await page.getByTestId('reference-add-dependsOn').press('Enter');
  await expect(needed).toHaveCount(3);
  await expect(needed.last()).toContainText('AGT-6950');
  await page.getByTestId('reference-remove-AGT-6901').click();
  await expect(needed).toHaveCount(2);
  await expect(needed.first()).toContainText('AGT-6902');
  expect(await page.evaluate(() => (window as unknown as { kept: boolean }).kept)).toBe(true);
});

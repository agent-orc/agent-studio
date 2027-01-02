import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { attemptsDelivery, documentDelivery, liveDelivery, mockDeliveryTab, TASK_REF, waitingDelivery } from '../helpers/delivery-tab-fixture';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/** AGT-5864: the Delivery tab of the card page. Fully mocked, no backend. */
test.use({ timezoneId: 'UTC', reducedMotion: 'reduce' });
const evidence = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'delivery');

async function open(page: Page, width: number, delivery: Parameters<typeof mockDeliveryTab>[1]): Promise<void> {
  await mockDeliveryTab(page, delivery);
  await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
  await page.goto(`/#/tasks/${TASK_REF}/delivery`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('delivery-steps')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByText('Unexpected application error')).toHaveCount(0);
}

async function capture(page: Page, name: string): Promise<void> {
  mkdirSync(evidence, { recursive: true });
  await page.waitForLoadState('networkidle');
  await page.screenshot({ path: join(evidence, `${name}.png`), animations: 'disabled' });
}

for (const [width, theme] of [[1440, 'light'], [390, 'light'], [1440, 'dark'], [390, 'dark']] as const) {
  test(`shows where the change is and how it got there at ${width} px in ${theme}`, async ({ page }) => {
    await open(page, width, waitingDelivery());
    await setTheme(page, theme);
    const steps = page.getByTestId('delivery-steps').getByRole('listitem');
    await expect(steps).toHaveText([/Delivered.*28 Dec, 07:48/, /On develop.*28 Dec, 11:58, through AGT-7015/,
      /Full check.*runs before the next deploy/, /Live.*with the next deploy/]);
    await expect(steps.nth(2)).toHaveAttribute('aria-current', 'step');
    await expect(page.getByTestId('delivery-chart-name')).toHaveText(['This card', 'AGT-7015', 'develop']);
    await expect(page.getByTestId('delivery-mark-stop')).toHaveCount(2);
    await expect(page.getByTestId('delivery-chart-pause')).toHaveCount(1);
    await capture(page, `after-${width}-${theme}`);

    // Panels share their edges, and the page never scrolls sideways.
    const boxes = await page.locator('app-task-delivery-tab .delivery-panel').evaluateAll(panels => panels.map(panel => {
      const box = panel.getBoundingClientRect();
      return [box.left, box.right, box.top, box.bottom];
    }));
    expect(boxes).toHaveLength(4);
    for (const box of boxes) expect(box.slice(0, 2)).toEqual(boxes[0].slice(0, 2));
    boxes.slice(1).forEach((box, index) => expect(Math.round(box[2] - boxes[index][3])).toBe(16));
    expect(await page.getByTestId('detail-panes').evaluate(panel => panel.scrollWidth - panel.clientWidth)).toBeLessThanOrEqual(0);

    await page.getByTestId('delivery-deploys').scrollIntoViewIfNeeded();
    await capture(page, `after-${width}-${theme}-tables`);

    // The content reaches the lower edge of the editor and scrolls to its last line.
    const panes = page.getByTestId('detail-panes');
    await panes.evaluate(element => { element.scrollTop = element.scrollHeight; });
    const edges = await panes.evaluate(element => ({
      last: [...element.querySelectorAll('.delivery-panel')].at(-1)!.getBoundingClientRect().bottom,
      panes: element.getBoundingClientRect().bottom,
      editor: document.querySelector('.studio-editor__main')!.getBoundingClientRect().bottom,
    }));
    expect(edges.last).toBeLessThanOrEqual(edges.panes);
    expect(Math.abs(edges.editor - edges.panes)).toBeLessThanOrEqual(1);
    await capture(page, `after-${width}-${theme}-end`);
  });
}

for (const width of [1440, 390] as const) {
  for (const count of [1, 3, 12]) {
    test(`draws ${count} attempts at ${width} px without overlapping labels`, async ({ page }) => {
      await open(page, width, attemptsDelivery(count));
      await expect(page.getByTestId('delivery-bar-attempt')).toHaveCount(count);
      const found = await page.getByTestId('delivery-chart').evaluate(chart => {
        const labels = [...chart.querySelectorAll<HTMLElement>('[data-chart-label]')].map(label => ({ text: label.textContent!.trim(),
          box: label.getBoundingClientRect(), host: label.closest('[data-testid^="delivery-bar"]')?.getBoundingClientRect() }));
        const overlaps = labels.flatMap((a, index) => labels.slice(index + 1).filter(b => a.box.left < b.box.right && b.box.left < a.box.right
          && a.box.top < b.box.bottom && b.box.top < a.box.bottom).map(b => `${a.text} / ${b.text}`));
        const cut = labels.filter(label => label.host && (label.box.left < label.host.left || label.box.right > label.host.right)).map(label => label.text);
        return { labels: labels.length, overlaps, cut };
      });
      expect(found).toEqual({ labels: expect.any(Number), overlaps: [], cut: [] });
      expect(found.labels).toBeGreaterThan(3);
      if (width === 390) {
        const scroll = page.getByTestId('delivery-chart-scroll');
        const name = page.getByTestId('delivery-chart-name').first();
        const before = await name.boundingBox();
        await scroll.evaluate(element => { element.scrollLeft = element.scrollWidth; });
        expect(await scroll.evaluate(element => element.scrollLeft)).toBeGreaterThan(100);
        expect((await name.boundingBox())?.x).toBe(before?.x);
      }
      await page.getByTestId('delivery-chart').screenshot({ path: join(evidence, `chart-${count}-attempts-${width}.png`), animations: 'disabled' });
    });
  }
}

test('opens a file of a stop on the Code tab and a card from its key', async ({ page }) => {
  await open(page, 1440, waitingDelivery());
  const stop = page.getByTestId('delivery-stop').nth(1);
  await expect(stop).toContainText('and 3 more');
  const files = stop.getByTestId('delivery-stop-files');
  const arrow = () => files.evaluate(button => {
    const middle = (selector: string) => {
      const box = button.querySelector(selector)!.getBoundingClientRect();
      return { x: (box.left + box.right) / 2, y: (box.top + box.bottom) / 2 };
    };
    return { glyph: middle('app-disclosure-marker svg'), count: middle('span') };
  });
  // The arrow stands on the line of its count and only turns when the row opens.
  const closed = await arrow();
  expect(Math.abs(closed.glyph.y - closed.count.y)).toBeLessThan(1);
  await files.click();
  await expect(files).toHaveAttribute('aria-expanded', 'true');
  const opened = await arrow();
  expect(Math.abs(opened.glyph.x - closed.glyph.x)).toBeLessThan(1);
  expect(Math.abs(opened.glyph.y - closed.glyph.y)).toBeLessThan(1);
  await page.getByTestId('delivery-stops').scrollIntoViewIfNeeded();
  await capture(page, 'after-1440-light-files');
  await stop.getByRole('button', { name: 'RunnerPlanes.cs' }).click();
  await expect(page.getByTestId('task-pane-tab-code')).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByTestId('code-file-name')).toContainText('RunnerPlanes.cs');
  await page.getByTestId('task-pane-tab-delivery').click();
  await page.getByRole('link', { name: 'AGT-6998' }).click();
  await expect(page).toHaveURL(/#\/tasks\/AGT-6998/);
});

test('marks the deploy that took the card live', async ({ page }) => {
  await open(page, 1440, liveDelivery());
  const rows = page.getByTestId('delivery-deploy');
  await expect(rows).toHaveCount(5);
  await expect(rows.first()).toContainText(/143\s*contains this card.*28 Dec, 13:52/);
  await expect(page.getByTestId('delivery-step-live')).toHaveAttribute('data-state', 'done');
  await capture(page, 'after-1440-light-live');
});

test('shows a document card with two steps and without stops or deploys', async ({ page }) => {
  await open(page, 1440, documentDelivery());
  await expect(page.getByTestId('delivery-steps').getByRole('listitem')).toHaveCount(2);
  await expect(page.getByTestId('delivery-stops')).toHaveCount(0);
  await expect(page.getByTestId('delivery-deploys')).toHaveCount(0);
  await capture(page, 'after-1440-light-document');
});

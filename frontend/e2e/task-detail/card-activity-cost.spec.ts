import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { CARD_KEY, installCard, openCard } from '../helpers/card-activity-cost-fixture';

/** Activity says where the time of a card went, Cost what it cost (AGT-5866). */
test.use({ timezoneId: 'UTC', locale: 'en-GB' });

const WIDTHS = [1440, 390] as const;
const size = (width: number) => ({ width, height: width === 390 ? 844 : 1000 });

/** Labels of both charts must not touch each other, and the page must not scroll sideways. */
async function expectReadable(page: Page): Promise<void> {
  const overlaps = await page.locator('[data-chart-label]:visible').evaluateAll(items => {
    const boxes = items.map(item => ({ text: item.textContent?.trim(), box: item.getBoundingClientRect() }));
    return boxes.flatMap((a, index) => boxes.slice(index + 1)
      .filter(b => a.box.left < b.box.right && b.box.left < a.box.right && a.box.top < b.box.bottom && b.box.top < a.box.bottom)
      .map(b => `${a.text} / ${b.text}`));
  });
  expect(overlaps).toEqual([]);
  expect(await page.evaluate(() => {
    const content = document.querySelector('[data-testid="detail-panes"]')!;
    return [document.documentElement.scrollWidth - document.documentElement.clientWidth, content.scrollWidth - content.clientWidth];
  })).toEqual([0, 0]);
}

/** One picture of the whole tab: the window grows until nothing below the tabs has to scroll. */
async function picture(page: Page, name: string): Promise<void> {
  const root = process.env['JOB_RESULTS_DIR'];
  if (!root) return;
  const window = page.viewportSize()!;
  const hidden = await page.getByTestId('detail-panes').evaluate(content => content.scrollHeight - content.clientHeight);
  await page.setViewportSize({ width: window.width, height: window.height + hidden });
  await page.screenshot({ path: path.join(root, name), animations: 'disabled' });
  await page.setViewportSize(window);
}

test('Activity: three levels, a row that opens and the log of an attempt', async ({ page }) => {
  await page.setViewportSize(size(1440));
  await installCard(page);
  await openCard(page, 'activity');

  await expect(page.getByTestId('card-time-row')).toHaveCount(4);
  await expect(page.getByTestId('card-time-span')).toHaveText('3d');
  await expect(page.getByTestId('card-time-shortened')).toContainText('2 pauses');

  const events = page.getByTestId('card-event');
  await expect(events).toHaveCount(13);
  const counts: number[] = [];
  for (const level of ['important', 'steps', 'everything']) {
    const choice = page.getByTestId(`card-events-${level}`);
    await choice.click();
    counts.push(Number((await choice.textContent())!.match(/\d+/)![0]));
    await expect(events).toHaveCount(counts.at(-1)!);
  }
  expect(counts).toEqual([...new Set(counts)].sort((a, b) => a - b));

  await page.getByTestId('card-events-important').click();
  const stop = events.filter({ hasText: 'after the host lost its connection' });
  await stop.getByTestId('card-event-toggle').click();
  await expect(stop.getByTestId('card-event-more')).toContainText('The host lost its connection during the run.');

  await expect(page.getByTestId('card-attempt-row')).toHaveCount(3);
  await page.getByTestId('card-attempt-2').click();
  const log = page.getByTestId('log-overlay');
  await expect(log).toContainText('Log of attempt 2');
  await expect(log).toContainText('Attempt 2: last line of the log');
  await expect(log).not.toContainText('Attempt 3');
  await page.getByTestId('log-overlay-close').click();
  await expect(log).toHaveCount(0);
});

test('Activity: a log longer than the page keeps still opens the right attempt', async ({ page }) => {
  await page.setViewportSize(size(1440));
  await installCard(page);
  const lines = Array.from({ length: 2600 }, (_, index) => ({
    timestamp: '2026-12-25T09:30:00Z', stream: 'stdout', text: index < 2 ? 'The first attempt wrote this' : index < 2598 ? `Line ${index}` : 'The last lines',
  }));
  await page.route(/\/api\/tasks\/[^/]+\/output(\?|$)/, route => route.fulfill({ contentType: 'application/json', body: JSON.stringify(lines) }));
  await openCard(page, 'activity');
  await page.getByTestId('card-attempt-1').click();
  const log = page.getByTestId('log-overlay');
  await expect(log).toContainText('The first attempt wrote this');
  await expect(log).not.toContainText('Line 7');
});

test('Activity: the open log of a running attempt stays while the log outgrows the page', async ({ page }) => {
  await page.setViewportSize(size(1440));
  await installCard(page, 'running');
  let length = 1990;
  await page.route(/\/api\/tasks\/[^/]+\/output(\?|$)/, route => route.fulfill({ contentType: 'application/json', body: JSON.stringify(
    Array.from({ length }, (_, index) => ({
      timestamp: '2026-12-28T11:20:00Z', stream: 'stdout', text: index === 6 ? 'The running attempt began here' : index === length - 1 ? `Newest of ${length}` : `Line ${index}`,
    }))) }));
  // Opened on Activity, the page polls the log from the start.
  await page.goto(`/#/tasks/${CARD_KEY}/activity`);
  await page.getByTestId('card-attempt-4').click();
  const log = page.getByTestId('log-overlay');
  await expect(log).toContainText('The running attempt began here');
  length = 2400;
  await expect(log).toContainText('Newest of 2400', { timeout: 20_000 });
  await expect(log).toContainText('The running attempt began here');
});

test('Activity: the live log leads while a run is active and follows the panels afterwards', async ({ page }) => {
  await page.setViewportSize(size(1440));
  const top = async (testId: string) => (await page.getByTestId(testId).boundingBox())!.y;
  await installCard(page, 'running');
  await openCard(page, 'activity');
  await expect(page.getByRole('heading', { name: 'Live protocol & steer' })).toBeVisible();
  expect(await top('pane-protocol')).toBeLessThan(await top('card-time-panel'));

  await installCard(page);
  await page.reload();
  await openCard(page, 'activity');
  await expect(page.getByRole('heading', { name: 'Log', exact: true })).toBeAttached();
  expect(await top('pane-protocol')).toBeGreaterThan(await top('card-events-panel'));
});

test('Cost: the sum, its parts, the neighbours, the records and the model', async ({ page }) => {
  await page.setViewportSize(size(1440));
  await installCard(page);
  await openCard(page, 'cost');

  await expect(page.getByTestId('card-cost-sum')).toHaveText('$11.55');
  await expect(page.getByTestId('card-cost-part')).toHaveText([/Build\s*\$10\.00/, /Repairs and joining\s*\$0\.80/, /Reviews\s*\$0\.75/]);
  await expect(page.getByTestId('card-cost-subscription')).toHaveText('What the tokens would cost at list prices. Your subscription does not charge it.');

  await expect(page.getByTestId('card-compare-row')).toHaveCount(6);
  await expect(page.getByTestId('card-compare-row').filter({ hasText: CARD_KEY })).toContainText('This card');
  await expect(page.getByRole('link', { name: 'FIX-90' })).toHaveAttribute('href', '#/tasks/FIX-90');

  await expect(page.getByTestId('card-record').first().locator('s')).toHaveCount(7);
  await expect(page.getByTestId('card-record').nth(1).locator('s')).toHaveCount(0);
  await expect(page.getByTestId('card-records-contained')).toBeVisible();
  await expect(page.getByTestId('card-records-sum')).toHaveText([/Sum of attempts\s*\$10\.80/, /Sum of reviews\s*\$0\.75/]);

  await expect(page.getByTestId('card-model-level')).toHaveText('high');
  await expect(page.getByTestId('chat-compose-model')).toBeDisabled();
  await page.getByTestId('card-cost-more-toggle').click();
  await expect(page.getByTestId('pipeline-token-usage')).toBeVisible();
  await expect(page.getByTestId('pipeline-token-usage')).not.toContainText('$20.80');
});

test('Cost: the model stands there once and Change model sets the route of the next round', async ({ page }) => {
  await page.setViewportSize(size(1440));
  await installCard(page, 'not-started');
  const models = [['claude-opus-5', 'Opus 5', true], ['claude-sonnet-5', 'Sonnet 5', false]].map(([id, label, isDefault]) => ({
    id, label, isDefault, multiplier: 1, vendor: 'anthropic', available: true, thinkingLevels: ['medium', 'high'], defaultThinkingLevel: 'high',
  }));
  await page.route(/\/api\/cli\/[^/]+\/models/, route => route.fulfill({ contentType: 'application/json', body: JSON.stringify({ models }) }));
  const writes: { path: string; body: unknown }[] = [];
  page.on('request', request => {
    if (request.method() === 'PUT') writes.push({ path: new URL(request.url()).pathname.split('/').at(-1)!, body: request.postDataJSON() });
  });
  await openCard(page, 'cost');

  const content = page.getByTestId('detail-panes');
  await expect(content.getByRole('heading', { name: /model/i })).toHaveText(['Model']);
  await expect(content.getByText(/opus.5/i)).toHaveCount(1);
  await expect(content.getByTestId('card-model-name')).toHaveText('Opus 5');

  await content.getByRole('button', { name: /^Change model/ }).click();
  await page.getByTestId('chat-model-picker-model-claude-sonnet-5').click();
  await expect(content.getByTestId('card-model-name')).toHaveText('Sonnet 5');
  await expect.poll(() => writes).toContainEqual({ path: 'model', body: expect.objectContaining({ model: 'claude-sonnet-5' }) });
});

test('Both tabs say why they are empty', async ({ page }) => {
  await page.setViewportSize(size(1440));
  await installCard(page, 'not-started');
  await openCard(page, 'activity');
  await expect(page.getByTestId('card-time-empty')).toContainText('has not started');
  await expect(page.getByTestId('card-attempts-empty')).toContainText('has not started');
  await openCard(page, 'cost');
  await expect(page.getByTestId('card-cost-empty')).toContainText('has not started');
  await expect(page.getByTestId('chat-compose-model')).toBeEnabled();
  await page.getByTestId('chat-compose-model').click();
  await expect(page.getByTestId('chat-model-picker')).toBeVisible();

  await installCard(page, 'no-usage');
  await page.reload();
  await openCard(page, 'cost');
  await expect(page.getByTestId('card-cost-empty')).toContainText('No usage is recorded');
  await expect(page.getByTestId('card-records-empty')).toContainText('No usage is recorded');
});

for (const width of WIDTHS) {
  for (const theme of ['light', 'dark'] as const) {
    test(`Activity and Cost are readable at ${width} px, ${theme}`, async ({ page }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      await page.setViewportSize(size(width));
      for (const pane of ['activity', 'cost'] as const) {
        // A card in review still takes another model, so the picture shows the button as it is used.
        await installCard(page, pane === 'activity' ? 'finished' : 'in-review', theme);
        await openCard(page, pane);
        await expect(page.getByTestId(pane === 'activity' ? 'card-event' : 'card-record').first()).toBeAttached();
        await expectReadable(page);
        await picture(page, `${pane}/${width}-${theme}.png`);
      }
      expect(errors).toEqual([]);
    });
  }
}

import { expect, test, type Page } from '@playwright/test';
import { listJobs } from '../helpers/jobs';
import { openCard, plantConcept } from '../helpers/concept-card';

const PANES = ['overview', 'brief', 'code', 'tests', 'delivery', 'pictures', 'team', 'activity', 'cost', 'related'] as const;

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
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

test('all lanes have the same tabs and the header stays put during panel scroll', async ({ page }) => {
  // The demo runner can finish Progress before this spec starts. Replay a real
  // card's core in each lane without moving the card or invoking a runner.
  const key = await codingCard();
  let lane = '2-ready';
  await page.route(/\/api\/tasks\/[^/]+\/core(?:\?|$)/, async route => {
    const headers = { ...route.request().headers() };
    delete headers['if-none-match'];
    const response = await route.fetch({ headers });
    if (response.status() !== 200) return route.fulfill({ response });
    const core = await response.json();
    await route.fulfill({ response, json: { ...core, lane } });
  });
  for (lane of ['2-ready', '3-progress', '5-human-review', '6-completed']) {
    await page.goto('/#/tasks/' + key);
    await page.reload({ waitUntil: 'domcontentloaded' });
    await expect(page.getByTestId('task-header')).toBeVisible();
    await expectPane(page, 'overview');
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: 850 });
      const row = page.getByRole('tablist', { name: 'Task panes' });
      await expect(row.getByRole('tab')).toHaveCount(10);
      await expect(row.getByRole('tab')).toHaveText(PANES.map(id => new RegExp('^' + id, 'i')));
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
      if (lane !== '5-human-review') continue;
      for (const id of ['overview', 'code', 'activity']) {
        await paneTab(page, id).click();
        await expectPane(page, id);
        const header = page.getByTestId('task-header');
        await expect(page.getByTestId('detail-panes').locator('.pane').first()).toBeVisible();
        const initial = [await header.boundingBox(), await row.boundingBox()];
        const panel = page.getByTestId('detail-panes');
        await panel.evaluate(el => {
          const spacer = document.createElement('div');
          spacer.style.height = '1500px';
          el.append(spacer);
          el.scrollTop = 320;
        });
        expect(await panel.evaluate(el => el.scrollTop)).toBeGreaterThan(0);
        expect([await header.boundingBox(), await row.boundingBox()]).toEqual(initial);
      }
    }
  }
});

test('each tab replaces the address and survives reload', async ({ page }) => {
  const key = await codingCard();
  await openTask(page, `#/tasks/${key}`);
  const length = await page.evaluate(() => history.length);
  for (const pane of [...PANES.slice(1), PANES[0]]) {
    await paneTab(page, pane).click();
    await expectPane(page, pane);
    await expect.poll(() => new URL(page.url()).hash).toBe(`#/tasks/${key}/${pane}`);
  }
  expect(await page.evaluate(() => history.length)).toBe(length);
  await page.reload();
  await expectPane(page, 'overview');
  await paneTab(page, 'related').click();
  await page.getByTestId('studio-task-pager-position').click();
  const picker = page.getByRole('dialog', { name: 'Cards by lane' });
  await expect(picker).toBeVisible();
  await picker.getByRole('button').filter({ hasNotText: /Close|^$/ }).filter({ hasNotText: key }).first().click();
  await expect.poll(() => new URL(page.url()).hash).toMatch(new RegExp('^#/tasks/(?!' + key + '/)[^/]+/related$'));
  await expectPane(page, 'related');
});

test('legacy routes and query views resolve to their canonical tabs', async ({ page }) => {
  const key = await codingCard();
  for (const [old, pane] of Object.entries({
    runs: 'activity', review: 'team', changes: 'code', relations: 'related', result: 'overview',
  })) {
    for (const address of ['/' + old, '?view=' + old]) {
      await openTask(page, `#/tasks/${key}${address}`);
      await expectPane(page, pane);
      await expect.poll(() => new URL(page.url()).hash).toBe(`#/tasks/${key}/${pane}`);
    }
  }
});

test('a concept card adds Concept directly after Brief', async ({ page }) => {
  const concept = await plantConcept('card-tabs');
  await openCard(page, concept, 'light');
  const tabs = page.getByRole('tablist', { name: 'Task panes' }).getByRole('tab');
  await expect(tabs).toHaveCount(11);
  await expect(tabs.nth(2)).toHaveText('Concept');
  await tabs.nth(2).click();
  await expectPane(page, 'concept');
});

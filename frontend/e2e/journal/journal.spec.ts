import { expect, test, type Page } from '@playwright/test';
import { CHECK, DECISION, DEPLOY, captureJournalFilters, drawPictures, mockJournal, type JournalBackend } from '../helpers/journal';
import { expectNoHorizontalOverflow, json, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5599: the page Journal of the Work group. The backend is mocked.
 * Screenshots go to `JOB_RESULTS_DIR/journal/`; the phone has `mobile/mobile-journal.spec.ts`.
 */
const capture = phoneCapture('journal');
let pictures: Awaited<ReturnType<typeof drawPictures>>;

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', timezoneId: 'UTC' });
test.beforeAll(async ({ browser }) => { pictures = await drawPictures(browser); });

async function openJournal(page: Page, theme: 'light' | 'dark' = 'light', change: Partial<JournalBackend> = {}) {
  const boot = await mockBackend(page);
  await page.route('**/api/v1/studio/board**', route => json(route, { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
    failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [] }));
  const backend = await mockJournal(page, pictures, change);
  await setTheme(page, theme);
  await page.goto('/#/journal');
  await expect(page.getByTestId('journal')).toBeVisible({ timeout: 30_000 });
  return { boot, backend };
}
const row = (page: Page, id: string) => page.locator(`[data-testid="journal-row"][data-entry="${id}"]`);

for (const theme of ['light', 'dark'] as const) {
  test(`the list and one entry of each kind, ${theme}`, async ({ page }) => {
    const { boot } = await openJournal(page, theme);
    await expect(page.getByTestId('journal-row')).toHaveCount(7);
    await expect(page.getByTestId('journal-line-new')).toHaveText('New since your last visit');
    await expect(row(page, DEPLOY).locator('img')).not.toHaveJSProperty('naturalWidth', 0);

    await captureJournalFilters(page, theme, capture);
    await row(page, DEPLOY).click();
    await expect(page.getByTestId('picture-comparison')).toBeVisible();
    await expect(page.getByTestId('picture-comparison').locator('img').first()).not.toHaveJSProperty('naturalWidth', 0);
    await expectNoHorizontalOverflow(page, 'changed');
    await capture(page, `changed-1440-${theme}`);

    await row(page, CHECK).click();
    await expect(page.getByTestId('journal-lesson')).toBeVisible();
    await expectNoHorizontalOverflow(page, 'learned');
    await capture(page, `learned-1440-${theme}`);

    await row(page, DECISION).click();
    await expect(page.getByTestId('journal-decide')).toBeVisible();
    await expect(page.getByTestId('journal-decide')).toHaveCSS('border-radius', '6px');
    await expectNoHorizontalOverflow(page, 'waits');
    await capture(page, `waits-1440-${theme}`);
    expect(boot.errors).toEqual([]);
  });
}

test('the page is an item of Work, filters by kind and leads to the page that answers a decision', async ({ page }) => {
  const { backend } = await openJournal(page);
  await expect(page.getByTestId('studio-nav-group-work').locator('.studio-nav__label').nth(1)).toHaveText('Journal');
  await page.getByTestId('journal-filter-waits').click();
  await expect(page.getByTestId('journal-row')).toHaveCount(1);
  expect(backend.reads.at(-1)).toContain('kind=waits');
  await page.getByTestId('journal-decide').click();
  await expect(page).toHaveURL(/#\/decisions/);
});

test('a narrow window shows the list, then the entry in its place', async ({ page }) => {
  await page.setViewportSize({ width: 820, height: 900 });
  await openJournal(page);
  await expect(page.getByTestId('journal-list')).toBeVisible();
  await expect(page.getByTestId('journal-entry')).toBeHidden();
  await expectNoHorizontalOverflow(page, 'narrow list');
  await row(page, CHECK).click();
  await expect(page.getByTestId('journal-entry')).toBeVisible();
  await expect(page.getByTestId('journal-list')).toBeHidden();
  await expectNoHorizontalOverflow(page, 'narrow entry');
  await page.getByTestId('journal-back').click();
  await expect(page.getByTestId('journal-list')).toBeVisible();
});

test('no entries', async ({ page }) => {
  await openJournal(page, 'light', { empty: true });
  await expect(page.getByTestId('journal-empty')).toContainText('Nothing here yet.');
  await capture(page, 'empty-1440-light');
});

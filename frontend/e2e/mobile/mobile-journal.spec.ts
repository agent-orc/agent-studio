import { expect, test, type Page } from '@playwright/test';
import { CHECK, DECISION, DEPLOY, drawPictures, mockJournal, type JournalBackend } from '../helpers/journal';
import { PHONES, boardTraffic, expectNoHorizontalOverflow, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';

/**
 * AGT-5599: the journal on the phone, `#/m/journal`: the list first, then one
 * entry per screen. The backend is mocked. Screenshots go to `JOB_RESULTS_DIR/mobile-journal/`.
 */
const capture = phoneCapture('mobile-journal');
let pictures: Awaited<ReturnType<typeof drawPictures>>;

test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', timezoneId: 'UTC' });
test.beforeAll(async ({ browser }) => { pictures = await drawPictures(browser); });

async function openJournal(page: Page, theme: 'light' | 'dark' = 'light', change: Partial<JournalBackend> = {}, address = '/#/m/journal') {
  const boot = await mockBackend(page);
  await mockJournal(page, pictures, change);
  await setTheme(page, theme);
  await load(page, address);
  await expect(page.getByTestId('mobile-page-title')).toBeVisible();
  return boot;
}
const row = (page: Page, id: string) => page.locator(`[data-testid="journal-row"][data-entry="${id}"]`);
const height = async (page: Page, id: string) => (await page.getByTestId(id).boundingBox())!.height;

for (const theme of ['light', 'dark'] as const) {
  test(`the list, then one entry of each kind per screen, ${theme}`, async ({ page }) => {
    const boot = await openJournal(page, theme);
    await expect(page.getByTestId('journal-row')).toHaveCount(7);
    await expect(page.getByTestId('journal-line-new')).toHaveText('New since your last visit');
    await expect(row(page, DEPLOY).locator('img')).not.toHaveJSProperty('naturalWidth', 0);
    for (const shown of await page.getByTestId('journal-row').all()) expect((await shown.boundingBox())!.height).toBeGreaterThanOrEqual(48);
    expect((await page.locator('.m-segments').boundingBox())!.height).toBeGreaterThanOrEqual(48);
    await expectNoHorizontalOverflow(page, 'list');
    await capture(page, `list-390-${theme}`);

    for (const [id, name, proof] of [[DEPLOY, 'changed', 'picture-comparison'], [CHECK, 'learned', 'journal-lesson'], [DECISION, 'waits', 'journal-decide']]) {
      await row(page, id).getByRole('link').tap();
      await expect(page.getByTestId(proof)).toBeVisible();
      await expect(page.getByTestId('journal-row')).toHaveCount(0);
      await expectNoHorizontalOverflow(page, name);
      await capture(page, `${name}-390-${theme}`);
      for (const link of await page.getByTestId('journal-entry').getByRole('link').all()) expect((await link.boundingBox())!.height).toBeGreaterThanOrEqual(48);
      if (id === DECISION) expect(await height(page, 'journal-decide')).toBeGreaterThanOrEqual(48);
      await page.getByTestId('mobile-page-back').tap();
      await expect(page.getByTestId('journal-row')).toHaveCount(7);
    }
    expect(boardTraffic(boot).filter(url => !url.includes('/screenshot?')), 'only the pictures of the entries').toEqual([]);
    expect(boot.errors).toEqual([]);
  });
}

test('Today leads to the journal, and an address opens one entry', async ({ page }) => {
  await openJournal(page, 'light', {}, '/#/m/today');
  await page.getByTestId('today-journal').tap();
  await expect(page).toHaveURL(/#\/m\/journal$/);
  await load(page, '/#/m/journal/' + encodeURIComponent(DECISION));
  await page.getByTestId('journal-decide').tap();
  await expect(page).toHaveURL(/#\/m\/decide\/card%7CDEMO-52%7C0$/);
  await load(page, '/#/m/journal/deploy%3Agone');
  await expect(page.getByTestId('mobile-state-empty')).toContainText('This entry is no longer in the journal.');
});

test('no entries, and the smaller phone', async ({ page }) => {
  await page.setViewportSize(PHONES[1]);
  await openJournal(page, 'light', { empty: true });
  await expect(page.getByTestId('mobile-state-empty')).toContainText('Nothing here yet.');
  await expectNoHorizontalOverflow(page, 'empty');
});

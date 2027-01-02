import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page, type TestInfo } from '@playwright/test';
import { cardFigures } from '../../src/app/features/task-detail/components/card-figures/testing/card-figures-fixtures';
import { TASK_REF } from '../helpers/delivery-tab-fixture';
import { cardPictures, mockPictures, type PicturesFixture } from '../helpers/card-pictures-fixture';
import { dismissDevErrorDialog, setSettledTheme, setTheme } from '../helpers/theme';

/**
 * The pictures of a card in one gallery, and the first of them on Overview (AGT-5869). Every server answer is
 * mocked. With JOB_RESULTS_DIR the pictures for the review go to `pictures/after-*.png` and `overview/after-*.png`.
 */
test.use({ timezoneId: 'UTC', reducedMotion: 'reduce' });
const DESKTOP = { width: 1440, height: 900 };
const PHONE = { width: 390, height: 844 };

async function open(page: Page, tail: string, fixture: PicturesFixture = {}, size = DESKTOP): Promise<string[]> {
  await page.clock.setFixedTime(new Date('2026-12-28T12:30:00Z'));
  const asked = await mockPictures(page, fixture);
  await page.setViewportSize(size);
  await page.goto(`/#/tasks/${TASK_REF}/${tail}`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('detail-panes')).toBeVisible({ timeout: 30_000 });
  return asked;
}

const large = (page: Page) => page.getByTestId('picture-large').locator('img');
const title = (page: Page) => page.getByTestId('scene-title');
const hash = (page: Page) => page.evaluate(() => location.hash);

test('changes the scene and its variants with the mouse, and a reload opens the same scene', async ({ page }) => {
  await open(page, 'pictures');
  await expect(title(page)).toHaveText('Board with its filter');
  await expect(page.getByTestId('scene-text')).toHaveText('The filter stands in the header. Each lane shows its count.');
  await expect(page.getByTestId('scene-place')).toHaveText('1 of 4');
  await expect(page.getByTestId('task-pane-tab-pictures-badge')).toHaveText('4');
  await expect(page.getByTestId('scene-previous')).toBeDisabled();
  await expect(large(page)).toHaveAttribute('src', /after-1440-light/);

  for (const [choice, file] of [['stage-before', 'before-1440-light'], ['device-phone', 'before-390-light'], ['theme-dark', 'before-390-dark']]) {
    await page.getByTestId(`picture-${choice}`).click();
    await expect(large(page)).toHaveAttribute('src', new RegExp(file));
  }
  await expect(page.getByTestId('picture-mark-text')).toHaveCount(2);

  // The next scene has no state before. It shows the closest picture and says what is missing.
  await page.getByTestId('scene-next').click();
  await expect(title(page)).toHaveText('Card head');
  await expect(page.getByTestId('scene-text')).toHaveText('After the change, at 1440 and 390 px, in light and dark.');
  await expect(large(page)).toHaveAttribute('src', /card-head%2Fafter-390-dark/);
  await expect(page.getByTestId('picture-stage-before')).toBeDisabled();
  await expect(page.getByTestId('picture-seen')).toHaveText('No, nobody has judged it yet');

  await page.getByTestId('picture-scene').nth(2).click();
  await expect(title(page)).toHaveText('Deploy list');
  await expect(page.getByTestId('picture-seen')).toHaveText('Not recorded');
  await page.getByTestId('picture-stage-after').click();
  await page.getByTestId('picture-version').selectOption({ label: '27 Dec, 21:10, attempt 1' });
  await expect(large(page)).toHaveAttribute('src', /deploy-list%2F1440-light/);
  await expect(page.getByTestId('picture-seen')).toHaveText('Yes');

  await expect.poll(() => hash(page)).toBe(`#/tasks/${TASK_REF}/pictures/deploy-list`);
  await page.reload();
  await expect(title(page)).toHaveText('Deploy list', { timeout: 30_000 });
  await expect(page.getByTestId('task-pane-tab-pictures')).toHaveAttribute('aria-selected', 'true');
  expect(await hash(page)).toBe(`#/tasks/${TASK_REF}/pictures/deploy-list`);
});

test('changes the scene and its variants with the keyboard, and Escape leaves the full screen', async ({ page }) => {
  await open(page, 'pictures/card-head');
  await expect(title(page)).toHaveText('Card head');
  await page.getByTestId('detail-panes').focus();
  await page.keyboard.press('ArrowRight');
  await expect(title(page)).toHaveText('Deploy list');
  await page.keyboard.press('ArrowLeft');
  await page.keyboard.press('ArrowLeft');
  await expect(title(page)).toHaveText('Board with its filter');
  await page.keyboard.press('ArrowLeft');
  await expect(page.getByTestId('scene-place')).toHaveText('1 of 4');

  // Inside a switch the arrow keys move between its options.
  await page.getByTestId('picture-stage-after').focus();
  await page.keyboard.press('ArrowLeft');
  await page.keyboard.press('Enter');
  await expect(large(page)).toHaveAttribute('src', /board%2Fbefore-1440-light/);
  await expect(page.getByTestId('scene-place')).toHaveText('1 of 4');

  await page.getByTestId('picture-fullscreen').focus();
  await page.keyboard.press('Enter');
  const gallery = page.getByTestId('pane-pictures');
  await expect.poll(async () => await gallery.boundingBox()).toEqual({ x: 0, y: 0, ...DESKTOP });
  await page.keyboard.press('ArrowRight');
  await expect(title(page)).toHaveText('Card head');
  await page.keyboard.press('Escape');
  await expect.poll(async () => (await gallery.boundingBox())!.width).toBeLessThan(DESKTOP.width);
  await expect(page.getByTestId('task-pane-tab-pictures')).toHaveAttribute('aria-selected', 'true');
});

test('shows the actual size inside the stage and hands the picture to the chat', async ({ page }) => {
  await open(page, 'pictures');
  const stage = page.getByTestId('picture-stage');
  await expect(large(page)).toBeVisible();
  const [room, shown] = [(await stage.boundingBox())!, (await large(page).boundingBox())!];
  expect(shown.y + shown.height).toBeLessThanOrEqual(room.y + room.height + 1);
  expect(shown.x + shown.width).toBeLessThanOrEqual(room.x + room.width + 1);
  await page.getByTestId('picture-size-actual').click();
  await expect.poll(async () => Math.round((await large(page).boundingBox())!.width)).toBeGreaterThan(1400);
  expect(await stage.evaluate(item => item.scrollWidth > item.clientWidth)).toBe(true);
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(DESKTOP.width);

  await page.getByTestId('picture-comment').click();
  await expect(page.getByTestId('chat-input')).toBeVisible();
  await expect(page.getByTestId('card-chat-about')).toContainText('Board with its filter, after, desktop, light');
  await page.getByTestId('scene-next').click();
  await expect(page.getByTestId('card-chat-about')).toContainText('Card head, after, desktop, light');
});

test('Overview loads one large picture, keeps its place while it loads and opens the gallery there', async ({ page }) => {
  let arrive!: () => void;
  const asked = await open(page, 'overview', { hold: new Promise<void>(resolve => { arrive = resolve; }) });
  const result = page.getByTestId('card-result');
  await expect(title(page)).toHaveText('Board with its filter');
  await expect.poll(() => asked).toEqual(['board/after-1440-light.png']);
  const places = () => page.evaluate(() => ['card-result', 'picture-large', 'card-result-done', 'pane-protocol']
    .map(id => { const box = document.querySelector(`[data-testid="${id}"]`)!.getBoundingClientRect(); return [id, box.top, box.height]; }));
  await page.waitForLoadState('domcontentloaded');
  await expect(page.getByTestId('pane-protocol')).toBeVisible();
  const before = await places();
  arrive();
  await expect.poll(() => large(page).evaluate((image: HTMLImageElement) => image.complete && image.naturalWidth)).toBeTruthy();
  expect(await places()).toEqual(before);
  expect(asked).toHaveLength(1);

  await expect(page.getByTestId('card-result-pictures')).toHaveText('4 pictures');
  await expect(page.getByTestId('card-result-done').getByRole('listitem')).toHaveCount(4);
  await result.getByTestId('scene-next').click();
  await expect(title(page)).toHaveText('Card head');
  await page.getByTestId('card-result-open').click();
  await expect(page.getByTestId('pane-pictures')).toBeVisible();
  await expect(title(page)).toHaveText('Card head');
  await expect.poll(() => hash(page)).toBe(`#/tasks/${TASK_REF}/pictures/card-head`);
});

test('Full result goes to the result document', async ({ page }) => {
  await open(page, 'overview');
  await page.getByTestId('card-result-full').click();
  await expect(page.getByTestId('pane-protocol')).toBeInViewport();
});

test('says why a card has no pictures', async ({ page }) => {
  const figures = cardFigures();
  const pictures = { scenes: [] };
  await open(page, 'pictures', { pictures, figures });
  await expect(page.getByTestId('pictures-empty')).toHaveText('This card changes 41 files of the interface, but its delivery has no pictures.');
  await expect(page.getByTestId('task-pane-tab-pictures-badge')).toHaveCount(0);
  await page.getByTestId('task-pane-tab-overview').click();
  await expect(page.getByTestId('card-result-empty')).toHaveText('This card changes 41 files of the interface, but its delivery has no pictures.');
  await page.unrouteAll({ behavior: 'ignoreErrors' });
  await open(page, 'pictures', { pictures, figures: { ...figures, code: { ...figures.code!, kinds: [{ kind: 'server', files: 3 }] } } });
  await page.reload();
  await expect(page.getByTestId('pictures-empty')).toHaveText('This card changes no interface, so it has no pictures.');
});

for (const [size, theme] of [[DESKTOP, 'light'], [PHONE, 'light'], [DESKTOP, 'dark'], [PHONE, 'dark']] as const)
  test(`keeps Retry at the message when the pictures could not be read, at ${size.width} px in ${theme}`, async ({ page }, info) => {
    let broken = true;
    await open(page, 'pictures', { broken: () => broken }, size);
    const failed = page.getByTestId('pictures-failed');
    const retry = failed.getByRole('button', { name: 'Retry' });
    await expect(failed).toContainText('The pictures could not be read.');
    await setSettledTheme(page, theme);
    await capture(page, info, 'pictures-error', `after-${size.width}-${theme}`);
    // Extra height of the panel must neither stretch the button nor move it away from its message.
    for (const height of ['auto', '640px']) {
      await failed.evaluate((panel, value) => { panel.style.height = value; }, height);
      const [message, button] = [(await failed.locator('p').boundingBox())!, (await retry.boundingBox())!];
      expect(button.height).toBeLessThanOrEqual(44);
      expect(button.width).toBeLessThan(120);
      expect(button.y).toBeLessThanOrEqual(message.y + message.height + 16);
    }
    broken = false;
    await retry.click();
    await expect(title(page)).toHaveText('Board with its filter');
  });

test('a phone begins with the phone picture and never scrolls sideways', async ({ page }) => {
  for (const pane of ['overview', 'pictures']) {
    await page.unrouteAll({ behavior: 'ignoreErrors' });
    await open(page, pane, {}, PHONE);
    await expect(large(page)).toHaveAttribute('src', /after-390-light/);
    await expect(page.getByTestId('picture-device-phone')).toHaveAttribute('aria-pressed', 'true');
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(PHONE.width);
    if (pane === 'pictures') {
      const tops = await page.evaluate(() => ['picture-stage', 'picture-scenes', 'picture-comment', 'picture-marks']
        .map(id => document.querySelector(`[data-testid="${id}"]`)!.getBoundingClientRect()).map(box => [box.top, box.bottom]));
      for (const [index, [top]] of tops.slice(1).entries()) expect(top).toBeGreaterThanOrEqual(tops[index][1]);
    }
    expect(await page.getByTestId('detail-panes').evaluate(item => item.scrollWidth - item.clientWidth)).toBe(0);
  }
});

for (const pane of ['pictures', 'overview'] as const) for (const [size, theme] of [[DESKTOP, 'light'], [PHONE, 'light'], [DESKTOP, 'dark'], [PHONE, 'dark']] as const)
  test(`picture of ${pane} at ${size.width} px in ${theme}`, async ({ page }, info) => {
    await open(page, pane, { pictures: cardPictures() }, size);
    await setTheme(page, theme);
    await expect.poll(() => large(page).evaluate((image: HTMLImageElement) => image.complete && image.naturalWidth)).toBeTruthy();
    if (pane === 'overview') await page.getByTestId('card-result').evaluate(item => item.scrollIntoView());
    await setSettledTheme(page, theme);
    await capture(page, info, pane, `after-${size.width}-${theme}`);
  });

async function capture(page: Page, info: TestInfo, folder: string, name: string): Promise<void> {
  const dir = join(process.env.JOB_RESULTS_DIR?.trim() || info.outputDir, folder);
  mkdirSync(dir, { recursive: true });
  await page.screenshot({ path: join(dir, `${name}.png`), animations: 'disabled' });
}

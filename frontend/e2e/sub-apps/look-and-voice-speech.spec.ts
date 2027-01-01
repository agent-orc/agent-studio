import { expect, test, type Page } from '@playwright/test';
import { LOOK, SPOKEN, STORED, mockLook, type LookBackend } from '../helpers/look-and-voice';
import { PHONES, expectNoHorizontalOverflow, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { expectTouchTargets, unlisted } from '../helpers/morning-round';
import { sounding } from '../helpers/round-sound';

/**
 * AGT-5611: the card "Voice and length" of "Look and voice". The backend and
 * Google are mocked, every sound is a silent file. Screenshots at 1440 and
 * 390 px in light and dark go to `JOB_RESULTS_DIR/look-and-voice-speech/`.
 */

const START = '/#/apps/look-and-voice/PROJ-001/TMI-1';
const CARD = '[data-testid="look-speech"]';
const store = phoneCapture('look-and-voice-speech');

async function open(page: Page, address = START): Promise<void> {
  await page.goto(address);
  await expect(page.getByTestId('look-speech')).toBeVisible();
}

function expectListed({ traffic }: LookBackend): void {
  expect(unlisted(traffic, [...LOOK.reads, ...LOOK.actions]), 'every request is in the manifest').toEqual([]);
  expect(traffic.errors).toEqual([]);
}

/** The whole card in one picture: the frame of the page scrolls inside itself. */
async function capture(page: Page, name: string): Promise<void> {
  const { width, height } = page.viewportSize()!;
  const card = await page.locator(CARD).evaluate(element => element.getBoundingClientRect().height);
  await page.setViewportSize({ width, height: Math.max(height, Math.ceil(card) + 240) });
  await page.locator(CARD).evaluate(element => element.scrollIntoView({ block: 'start' }));
  await store(page, name);
  await page.setViewportSize({ width, height });
}

const times = (page: Page, place: string) => page.getByTestId('look-speech').getByRole('radiogroup', { name: `Length: ${place}` }).locator('small').allTextContents();
const playButtons = (page: Page) => page.getByTestId('look-speech').getByRole('button', { name: /^Play/ });

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

test.describe('desktop at 1440 px', () => {
  test.use({ viewport: { width: 1440, height: 900 } });

  test('the text of today plays with the marked word, and a voice, a speed and a length are saved together', async ({ page }) => {
    const backend = await mockLook(page);
    await open(page);
    const play = page.getByTestId('look-play');
    // The round decides: 60 s are left to six members, so this one says its first part.
    await expect(play).toHaveText(/Play the text of today\s+0:/);
    expect(await sounding(page), 'no sound without a click').toBe(0);
    expect(await times(page, 'Morning round')).toEqual(['0:05', '0:12', '0:21', '0:31']);
    expect(await times(page, 'Report')).toEqual(['0:05', '0:12', '0:21', '0:31']);
    await expect(page.getByTestId('look-length-round-auto')).toBeChecked();
    await expect(page.getByTestId('look-length-chat-2')).toBeChecked();
    await expect(page.getByTestId('look-length-alert-1')).toBeChecked();
    await expect(page.getByTestId('look-length-report-4')).toBeChecked();

    await page.getByTestId('look-length-round-2').check();
    await expect(play).toHaveText(/0:12/);
    await play.click();
    await expect.poll(() => sounding(page)).toBe(1);
    await expect(play).toHaveText('Stop');
    await expect(page.getByTestId('round-speaker-text')).toHaveText(SPOKEN[0]);
    await expect(page.getByTestId('round-speaker-text').locator('[data-now]')).toHaveCount(1);
    await expect(page.getByTestId('round-speaker-face')).toHaveAttribute('src', (await page.getByTestId('look-picture-large').getAttribute('src'))!);
    await page.getByTestId('round-more').click();
    await page.getByTestId('round-shorter').click();
    await expect(page.getByTestId('round-shorter')).toHaveAttribute('aria-disabled', 'true');

    // Another speed applies to what plays, and shortens every time.
    await page.getByTestId('look-speed-1.3').click();
    await expect.poll(() => sounding(page)).toBe(1);
    expect(await times(page, 'Chat')).toEqual(['0:04', '0:10', '0:16', '0:24']);
    await play.click();
    expect(await sounding(page)).toBe(0);
    expect(backend.samples, 'the text of today costs nothing').toEqual([]);

    // A sample is asked for once, and only after a click.
    await page.getByTestId('look-voice-play-Sadaltager').click();
    await expect.poll(() => sounding(page)).toBe(1);
    await expect(page.getByTestId('round-speaker-text')).toHaveText('Good morning. This is how I will read the round to you.');
    await expect(page.getByTestId('look-voice-play-Sadaltager')).toHaveAttribute('aria-label', 'Stop Sadaltager');
    await page.getByTestId('look-voice-play-Sadaltager').click();
    expect(await sounding(page)).toBe(0);
    await page.getByTestId('look-voice-play-Sadaltager').click();
    await expect.poll(() => sounding(page)).toBe(1);
    expect(backend.samples).toEqual(['Sadaltager']);
    await expect(page.getByTestId('look-voice-Gacrux'), 'hearing a voice does not choose it').toBeChecked();

    await page.getByTestId('look-voice-Sadaltager').check();
    await play.click();
    await expect(play).toHaveText('Play a sample');
    await expect(page.getByTestId('look-play-hint')).toHaveText('The text of today is spoken by Gacrux. Studio speaks it anew after you save.');

    // The voice of a colleague carries the name, also in the long list.
    await page.getByTestId('look-more-voices').click();
    const groups = page.getByTestId('look-voice-groups');
    await expect(groups.getByRole('heading')).toHaveText(['Calm', 'Clear', 'Firm', 'Lively', 'Friendly']);
    await expect(groups.getByRole('radio')).toHaveCount(30);
    await expect(page.getByTestId('look-any-voice-tile-Kore')).toContainText('Voice of Jordan');
    await expect(page.getByTestId('look-any-voice-tile-Charon')).toContainText('Voice of Avery, Ellis');
    await expect(page.getByTestId('look-any-voice-Sadaltager')).toBeChecked();
    await page.getByTestId('look-any-voice-Kore').check();
    await expect(page.getByTestId('look-more-voices')).toContainText('Kore is chosen');
    await expect(page.getByTestId('look-state')).toHaveText('Not saved yet.');
    expect(backend.writes, 'nothing is written before Save').toEqual([]);

    // The server prepares the new sound; the page waits for it.
    await page.getByTestId('look-save').click();
    backend.speech = { ...backend.speech, state: 'preparing' };
    await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
    const { memberSettings } = backend.definition;
    expect(memberSettings!['TMI-1'].presentation).toMatchObject({ speech: { voice: 'Kore', rate: 1.3 }, answerLength: { chat: 2, alert: 1, round: 2, report: 4 } });
    expect(memberSettings!['TMI-7'].presentation).toMatchObject({ speech: { voice: 'Charon', rate: 1 } });
    expectListed(backend);
  });

  test('Discard returns to the stored voice, speed and length, and the next member stops the sound', async ({ page }) => {
    const backend = await mockLook(page, { presentationStyle: { set: 'birds' }, memberSettings: { 'TMI-4': { presentation: { ...STORED, speech: { voice: 'Orus', rate: 0.9 } } } } });
    await open(page, '/#/apps/look-and-voice/PROJ-001/TMI-4');
    await expect(page.getByTestId('look-voice-Orus')).toBeChecked();
    await expect(page.getByTestId('look-speed-0.9')).toHaveAttribute('aria-pressed', 'true');
    await expect(page.getByTestId('look-length-report-4'), 'a file without a report length').toBeChecked();
    await page.getByTestId('look-voice-Erinome').check();
    await page.getByTestId('look-speed-1.15').click();
    await page.getByTestId('look-length-report-1').check();
    await page.getByTestId('look-length-round-auto').check();
    await page.getByTestId('look-discard').click();
    await expect(page.getByTestId('look-voice-Orus')).toBeChecked();
    await expect(page.getByTestId('look-speed-0.9')).toHaveAttribute('aria-pressed', 'true');
    await expect(page.getByTestId('look-length-report-4')).toBeChecked();
    await expect(page.getByTestId('look-length-round-3')).toBeChecked();
    expect(backend.writes).toEqual([]);

    await page.getByTestId('look-voice-play-Orus').click();
    await expect.poll(() => sounding(page)).toBe(1);
    await page.getByTestId('look-member-TMI-7').getByRole('radio').check();
    await expect.poll(() => sounding(page)).toBe(0);
    // A member outside the round has no text of today, so its lengths have no time.
    await expect(page.getByTestId('look-play-hint')).toHaveText('There is no spoken text of Avery today.');
    expect(await times(page, 'Chat')).toEqual(['–', '–', '–', '–']);
    expectListed(backend);
  });

  for (const [name, change, text, link] of [
    ['setting-off', { speech: { state: 'off', members: [] } }, 'The spoken round is switched off for this project, so no voice can be heard.', /#\/projects\/fixture-project\/settings\/general$/],
    ['no-key', { budget: { keyStored: false } }, 'Studio has no Google key for voices yet, so no voice can be heard.', /#\/workspace\/settings\/gemini$/],
    ['limit', { budget: { usedUsd: 5 } }, 'The limit for spoken text is reached for this month, so no voice can be heard.', /#\/projects\/fixture-project\/settings\/general$/],
  ] as const) {
    test(`"${name}": a voice can be chosen and not heard, and the page says why`, async ({ page }) => {
      const backend = await mockLook(page);
      Object.assign(backend, { speech: { ...backend.speech, ...('speech' in change ? change.speech : {}) }, budget: { ...backend.budget, ...('budget' in change ? change.budget : {}) } });
      await open(page);
      await expect(page.getByTestId('look-silence')).toContainText(text);
      await expect(page.getByTestId('look-silence').getByRole('link')).toHaveAttribute('href', link);
      await page.getByTestId('look-more-voices').click();
      const buttons = playButtons(page);
      await expect(buttons).toHaveCount(34);
      for (const button of await buttons.all()) await expect(button).toBeDisabled();
      await page.getByTestId('look-any-voice-Puck').check();
      await page.getByTestId('look-speed-1.15').click();
      await page.getByTestId('look-save').click();
      await expect(page.getByTestId('look-state')).toHaveText('Saved for the whole team.');
      expect(backend.definition.memberSettings!['TMI-1'].presentation).toMatchObject({ speech: { voice: 'Puck', rate: 1.15 } });
      expect(backend.samples).toEqual([]);
      expectListed(backend);
    });
  }

  test('a sample that fails says so, and a key that Google refuses ends the tries', async ({ page }) => {
    await mockLook(page);
    await open(page);
    const refuse = (status: number, errorCode: string) => page.route('**/api/workspace/speech/sample', route =>
      route.fulfill({ status, contentType: 'application/json', body: JSON.stringify({ errorCode, error: '' }) }), { times: 1 });
    await refuse(502, 'speech-failed');
    await page.getByTestId('look-voice-play-Enceladus').click();
    await expect(page.getByTestId('look-sound-problem')).toHaveText('There is no sound for this voice now. Try again in a minute.');
    await refuse(409, 'no-key');
    await page.getByTestId('look-voice-play-Enceladus').click();
    await expect(page.getByTestId('look-silence')).toContainText('Studio has no Google key');
    await expect(page.getByTestId('look-voice-play-Enceladus')).toBeDisabled();
  });
});

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390] as const) {
    test(`the card at ${width} px, ${theme}`, async ({ browser }) => {
      const context = await browser.newContext({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce',
        ...(width === 390 ? { viewport: PHONES[0], hasTouch: true, isMobile: true } : { viewport: { width, height: 900 } }) });
      const page = await context.newPage();
      await setTheme(page, theme);
      const backend = await mockLook(page);
      await open(page);
      const check = async (name: string) => {
        await expectNoHorizontalOverflow(page, `${name} at ${width} px`, '[data-testid="look-members"]');
        if (width === 390) await expectTouchTargets(page, name);
        await capture(page, `${name}-${width}--${theme}`);
      };
      await check('ready');
      await page.getByTestId('look-play').click();
      await expect(page.getByTestId('round-speaker-text').locator('[data-now]')).toHaveCount(1);
      await check('plays');
      await page.getByTestId('look-play').click();
      await page.getByTestId('look-more-voices').click();
      await check('all-voices');

      backend.speech = { state: 'off', members: [] };
      await page.reload();
      await expect(page.getByTestId('look-silence')).toBeVisible();
      await check('setting-off');
      backend.speech = { state: 'no-key', members: [] };
      backend.budget.keyStored = false;
      await page.reload();
      await expect(page.getByTestId('look-silence')).toContainText('Google key');
      await check('no-key');
      expectListed(backend);
      await context.close();
    });
  }
}

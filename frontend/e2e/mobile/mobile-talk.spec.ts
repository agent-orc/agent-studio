import { expect, test, type Page } from '@playwright/test';
import { readdirSync } from 'fs';
import * as path from 'path';
import { PHONES, expectNoHorizontalOverflow, phoneCapture, setTheme } from '../helpers/mobile-phone';
import {
  ON, QUESTION_ADDRESS, QUESTION_ID, QUESTION_TITLE, SETUP, fakeWakeLock, mockStudio, setVisible, type Message, type Studio,
} from './fixtures/talk-studio';

/**
 * AGT-5595: talk to a member from Today, from a question and from Team at 390x844. The browser is real, with its
 * fake microphone and the policies of the delivered shell; Studio, Google and the wake lock are fakes.
 * Screenshots of every state in light and dark go to `JOB_RESULTS_DIR/mobile-talk/`.
 */

const capture = phoneCapture('mobile-talk');
const hears = (text: string) => ({ serverContent: { inputTranscription: { text } } });
/** `seconds` of a quiet tone with its words. */
const answers = (text: string, seconds = 0.04) => ({ serverContent: { outputTranscription: { text }, modelTurn: { parts: [{ inlineData: {
  mimeType: 'audio/pcm;rate=24000',
  data: Buffer.from(Int16Array.from({ length: 24_000 * seconds }, (_, index) => 800 * Math.sin(index / 9)).buffer).toString('base64'),
} }] }, turnComplete: true } });
const calls = (name: string, args: object) => ({ toolCall: { functionCalls: [{ id: `call-${name}`, name, args }] } });
const LOOKUP = { spoken: 'It takes one hour.', text: 'The move takes **one hour**. The test took 48 minutes.', sources: ['FIX-9'], mark: 'proven' };

/** The visual review reads twelve pictures, in the order of their names; the numbers put these before all others. */
const FIRST = ['01-team-row', '02-talk-running', '03-talk-paused', '04-talk-ended'].flatMap(name => ['dark', 'light'].map(theme => `${name}-390-${theme}.png`));

test.use({
  viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', timezoneId: 'UTC', locale: 'en-GB',
  // The headless browser has no permission prompt; its fake one always agrees.
  launchOptions: { args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'] },
});

const state = (page: Page) => page.getByTestId('talk-state');
const talkButton = (page: Page, name: string | RegExp) => page.getByRole('button', { name });
const wake = (page: Page) => page.evaluate(() => {
  const { requests, released, held, inTap, microphoneBefore } = (window as unknown as { wake: Message }).wake;
  return { requests, released, held, inTap, microphoneBefore };
});

async function begin(page: Page, address = '/#/m/today', name: string | RegExp = 'Talk to Rowan'): Promise<void> {
  await page.goto(address);
  await talkButton(page, name).tap();
  await expect(page).toHaveURL(/#\/m\/talk$/);
  await expect(state(page)).toHaveText('Listening');
}

async function denyMicrophone(page: Page): Promise<void> {
  await page.addInitScript(() => {
    navigator.mediaDevices.getUserMedia = () => Promise.reject(new DOMException('Denied.', 'NotAllowedError'));
  });
}

async function expectTouchTargets(page: Page): Promise<void> {
  for (const button of await page.locator('.m-app button:visible, .m-app a.btn:visible').all())
    expect((await button.boundingBox())!.height, await button.innerText()).toBeGreaterThanOrEqual(48);
}

for (const entry of [
  { from: 'Today', address: '/#/m/today', button: 'Talk to Rowan', member: 'prs_rowan', place: 'today', title: 'Today',
    text: [`Question 1: ${QUESTION_TITLE} 4 cards wait for it.`, 'The websites run on the new server'], back: 'mobile-page-today' },
  { from: 'a question', address: QUESTION_ADDRESS, button: 'Talk to Sam about it', member: 'prs_sam', place: 'question', title: QUESTION_TITLE,
    text: [`Question 1: ${QUESTION_TITLE}`, 'On Friday evening. Recommended by Sam.', 'Only the owner can decide this.'], back: 'decide-question' },
  { from: 'the team', address: '/#/m/team', button: 'Talk to the team', member: 'prs_rowan', place: 'team', title: 'The team',
    text: ['Iris, Design lead: Works.', 'Noah: All servers answer.'], back: 'mobile-page-team' },
  { from: 'a row of the team', address: '/#/m/team', button: 'Talk to Iris', member: 'prs_iris', place: 'member', title: 'The work of Iris',
    text: ['Last result: The phone pages follow the design rules.', 'The websites run on the new server: On track'], back: 'mobile-page-team' },
  { from: 'the page of a member', address: '/#/m/team/member/prs_iris', button: 'Talk to Iris', member: 'prs_iris', place: 'member', title: 'The work of Iris',
    text: ['Purpose: Keeps the look of the Studio in one style.'], back: 'mobile-page-team-member' },
]) {
  test(`one tap on ${entry.from} starts the conversation with its page as context, and Back ends it`, async ({ page }) => {
    const studio = await mockStudio(page);
    await page.goto(entry.address);
    await expect(talkButton(page, entry.button)).toBeEnabled();
    expect([studio.outside, studio.sessions, (await wake(page)).requests], 'nothing starts before the tap').toEqual([[], [], 0]);
    await expectTouchTargets(page);
    await talkButton(page, entry.button).tap();
    await expect(state(page)).toHaveText('Listening');
    expect(studio.sessions).toHaveLength(1);
    expect(studio.sessions[0]).toMatchObject({ instanceId: entry.member, place: entry.place, pageTitle: entry.title });
    for (const text of entry.text) expect(studio.sessions[0]['pageText']).toContain(text);
    expect(studio.sent[0]).toEqual({ setup: SETUP });
    expect(studio.outside, 'one connection, to Google').toHaveLength(1);
    await expect(page.getByTestId('mobile-page-talk').locator('app-mobile-face'), 'the portrait, or the letter of a role without one').toBeVisible();
    await expect.poll(studio.speech, 'the microphone is heard').toBeGreaterThan(3);
    await page.getByTestId('mobile-page-back').tap();
    await expect(page.getByTestId(entry.back)).toBeVisible();
    await expect.poll(studio.closed).toBe(1000);
    expect(await wake(page)).toMatchObject({ requests: 1, released: 1, held: 0 });
    expect(studio.errors).toEqual([]);
  });
}

test('the page shows who speaks, thinks and looks something up; mute and end', async ({ page }) => {
  const studio = await mockStudio(page);
  await begin(page);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Rowan');
  await expect(page.getByTestId('talk-google')).toContainText('go to Google');
  studio.say(hears('How long does '));
  studio.say(hears('the move take?'));
  await expect(page.getByTestId('talk-lines').locator('p')).toHaveText([/You\s*How long does the move take\?/]);
  await expect(state(page)).toHaveText('Thinking');
  studio.say(calls('look_up', { question: 'How long does the move take?' }));
  await expect(state(page)).toHaveText('Looking something up');
  await expect(page.getByTestId('talk-lookup')).toContainText('Looking it up');
  studio.finishLookup(LOOKUP);
  await expect(page.getByTestId('talk-lookup')).toHaveText(/Proven\s*How long does the move take\?\s*The move takes one hour\. The test took 48 minutes\./);
  studio.say(answers('It takes one hour.', 3));
  await expect(state(page)).toHaveText('Speaking');
  await expect(page.getByTestId('talk-lines').locator('p').last()).toHaveText(/Rowan\s*It takes one hour\./);
  await expect(state(page)).toHaveText('Listening');
  studio.say(calls('note', { kind: 'follow-up', text: 'Ask Sam about Friday.' }));
  await expect(page.getByTestId('talk-notes')).toContainText('Ask Sam about Friday.');
  expect(await page.locator('.m-app').innerText(), 'no ids and no Markdown').not.toMatch(/FIX-\d|prs_|\*\*/);

  await page.getByTestId('talk-mute').tap();
  await expect(state(page)).toHaveText('Your microphone is off');
  await page.getByTestId('talk-mute').tap();
  await expect(state(page)).toHaveText('Listening');
  await expectTouchTargets(page);
  await expectNoHorizontalOverflow(page, 'talk');

  await page.getByTestId('talk-end').tap();
  await expect(state(page)).toHaveText('Ended');
  await expect.poll(studio.closed).toBe(1000);
  await expect(page.getByTestId('talk-lines'), 'the words stay until the page closes').toBeVisible();
  await page.getByTestId('talk-again').tap();
  await expect(state(page)).toHaveText('Listening');
  expect(studio.sessions).toHaveLength(2);
  expect(studio.errors).toEqual([]);
});

test('a refused microphone shows how to allow it and offers writing; nobody asks Google', async ({ page }) => {
  const studio = await mockStudio(page);
  await denyMicrophone(page);
  await page.goto('/#/m/today');
  await talkButton(page, 'Talk to Rowan').tap();
  await expect(page.getByTestId('talk-denied')).toContainText('allow the microphone');
  await expect(page.getByTestId('talk-again')).toHaveText('Try again');
  expect([studio.sessions, studio.outside]).toEqual([[], []]);
  expect(await wake(page)).toMatchObject({ requests: 1, released: 1 });
  await page.getByTestId('talk-write').tap();
  await expect(page).toHaveURL(/#\/projects\/(fixture-project|PROJ-001)/);
});

for (const [name, setting] of [
  ['there is no key', { ...ON, keyStored: false }], ['the setting is off', { ...ON, enabled: false }],
  ['the person is not the Owner', { ...ON, canEdit: false }], ['the server does not know the setting', []],
] as const) {
  test(`while ${name} every button writes`, async ({ page }) => {
    const studio = await mockStudio(page, { setting });
    await page.goto(QUESTION_ADDRESS);
    await expect(talkButton(page, 'Write to Sam')).toBeEnabled();
    await page.goto('/#/m/team/member/prs_iris');
    await expect(talkButton(page, 'Write to Iris')).toHaveCount(1);
    await page.goto('/#/m/team');
    await expect(talkButton(page, /^Write to/)).toHaveCount(4);
    await page.goto('/#/m/today');
    await expect(talkButton(page, /^Talk/)).toHaveCount(0);
    await talkButton(page, 'Write to Rowan').tap();
    await expect(page).toHaveURL(/#\/projects\/(fixture-project|PROJ-001)/);
    expect([studio.sessions, studio.outside, (await wake(page).catch(() => ({ requests: 0 }))).requests]).toEqual([[], [], 0]);
  });
}

test('a proposed answer decides nothing; the link opens the question, and only the tap there answers', async ({ page }) => {
  const studio = await mockStudio(page);
  await begin(page);
  studio.say(hears('Take Friday. Yes, do it.'));
  studio.say(calls('propose_answer', { question: 1, answer: 'On Friday evening' }));
  const proposal = page.getByTestId('talk-proposal');
  await expect(proposal).toContainText('On Friday evening');
  await expect(proposal).toContainText(QUESTION_TITLE);
  await expect(proposal).toContainText('Nothing is decided yet.');
  await expect.poll(() => studio.sent.at(-1)?.['toolResponse']?.functionResponses[0].response.result).toBe('The page shows the proposal. Nothing is decided.');
  studio.say(calls('propose_answer', { question: 7, answer: 'Yes' }));
  await expect.poll(() => studio.sent.at(-1)?.['toolResponse']?.functionResponses[0].response.error).toBe('This call is not possible.');
  await expect(proposal).toHaveCount(1);

  await page.getByTestId('talk-proposal-open').tap();
  await expect(page).toHaveURL(new RegExp(`#/m/decide/${encodeURIComponent(QUESTION_ID).replace(/[.|]/g, '.')}`));
  await expect.poll(studio.closed, 'leaving the page ends the conversation').toBe(1000);
  const written = () => studio.writes.filter(write => !/attention\/detail|voice-session|reference-status/.test(write));
  await expect(page.getByTestId('decide-answer')).toBeEnabled();
  await page.clock.fastForward(10_000);
  expect(written(), 'nothing was answered').toEqual([]);
  await page.getByTestId('decide-answer').tap();
  await expect(page.getByTestId('mobile-undo')).toContainText('You chose “On Friday evening”');
  await page.clock.fastForward(6000);
  await expect.poll(written, 'the tap answers').toEqual(['POST /api/tasks/FIX-1/decision']);
});

test('a locked screen ends the conversation and says so', async ({ page }) => {
  const studio = await mockStudio(page);
  await begin(page);
  await setVisible(page, false);
  await page.clock.fastForward(6000);
  await setVisible(page, true);
  await expect(page.getByTestId('talk-ending')).toHaveText('The conversation ended because the screen was locked or another app was open.');
  await expect(state(page)).toHaveText('Ended');
  await expect.poll(studio.closed).toBe(1000);
  expect((await wake(page)).held).toBe(0);
});

test('a hidden page stops the speech at once, and after a short look away only a tap sends it again', async ({ page }) => {
  const studio = await mockStudio(page);
  await begin(page);
  await expect.poll(studio.speech).toBeGreaterThan(3);
  await setVisible(page, false);
  await expect.poll(() => studio.sent.at(-1), 'Google hears that the microphone is off').toEqual({ realtimeInput: { audioStreamEnd: true } });
  const before = studio.speech();
  // The microphone gives about 15 parts in a second.
  await page.waitForTimeout(1000);
  expect(studio.speech(), 'a hidden page sends no speech').toBe(before);

  await setVisible(page, true);
  await expect(state(page)).toHaveText('Paused');
  await expect(page.getByTestId('talk-paused')).toContainText('Your microphone is off.');
  await expectTouchTargets(page);
  await page.waitForTimeout(1000);
  expect(studio.speech(), 'coming back alone sends no speech').toBe(before);

  await page.getByTestId('talk-continue').tap();
  await expect(state(page)).toHaveText('Listening');
  await expect.poll(studio.speech).toBeGreaterThan(before + 3);
  expect([studio.sessions.length, studio.closed()], 'it is the same conversation').toEqual([1, undefined]);
  expect(studio.errors).toEqual([]);
});

test('a call ends the conversation and says so', async ({ page }) => {
  await mockStudio(page);
  await page.addInitScript(() => {
    const open = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia = async constraints => {
      const stream = await open(constraints);
      Object.assign(window, { track: stream.getAudioTracks()[0] });
      return stream;
    };
  });
  await begin(page);
  await page.evaluate(() => (window as unknown as { track: MediaStreamTrack }).track.dispatchEvent(new Event('mute')));
  await page.clock.fastForward(2500);
  await expect(page.getByTestId('talk-ending')).toHaveText('The conversation ended because a call or another app took the microphone.');
});

test.describe('the wake lock', () => {
  test('is requested once in the tap, before the microphone, again after a look away, and released on every end', async ({ page }) => {
    const studio = await mockStudio(page);
    await begin(page);
    expect(await wake(page)).toEqual({ requests: 1, released: 0, held: 1, inTap: [true], microphoneBefore: false });
    await setVisible(page, false);
    expect((await wake(page)).held).toBe(0);
    await setVisible(page, true);
    await expect.poll(async () => (await wake(page)).held).toBe(1);
    expect((await wake(page)).requests).toBe(2);
    await expect(state(page)).toHaveText('Paused');
    await expect(page.getByTestId('talk-screen')).toHaveCount(0);

    await page.getByTestId('talk-end').tap();
    expect((await wake(page)).held, 'the person ends it').toBe(0);
    await setVisible(page, false);
    await setVisible(page, true);
    expect((await wake(page)).requests, 'no conversation, no lock').toBe(2);

    await page.getByTestId('talk-again').tap();
    await expect(state(page)).toHaveText('Listening');
    expect(await wake(page)).toMatchObject({ requests: 3, held: 1 });
    await page.clock.fastForward(91_000);
    await expect(page.getByTestId('talk-ending')).toHaveText('The conversation ended after 90 seconds of silence.');
    expect((await wake(page)).held, 'silence ends it').toBe(0);
    expect(studio.errors).toEqual([]);
  });

  for (const mode of ['missing', 'refuses'] as const) {
    test(`that ${mode === 'missing' ? 'is missing' : 'is refused'} leaves one line, and the conversation goes on`, async ({ page }) => {
      await mockStudio(page, { wake: mode });
      await begin(page);
      await expect(page.getByTestId('talk-screen')).toHaveText('Your screen may turn off. Touch it now and then.');
      await page.getByTestId('talk-end').tap();
      await expect(page.getByTestId('talk-screen')).toHaveCount(0);
    });
  }

  test('that the browser drops on a visible page leaves the same line', async ({ page }) => {
    await mockStudio(page);
    await begin(page);
    await expect(page.getByTestId('talk-screen')).toHaveCount(0);
    await page.evaluate(() => (window as unknown as { wake: { locks: { release(): void }[] } }).wake.locks[0].release());
    await expect(page.getByTestId('talk-screen')).toBeVisible();
    await expect(state(page)).toHaveText('Listening');
  });
});

test('an address opened without a conversation says where to start one', async ({ page }) => {
  const studio = await mockStudio(page);
  await page.goto('/#/m/talk');
  await expect(page.getByTestId('mobile-state-empty')).toContainText('No conversation is open.');
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/today$/);
  expect(studio.outside).toEqual([]);
});

for (const theme of ['light', 'dark'] as const) {
  test.describe(`pictures in ${theme}`, () => {
    const shoot = async (page: Page, name: string) => {
      expect(name > FIRST.at(-1)!, `${name} comes after the pictures that the visual review needs`).toBe(true);
      await expectNoHorizontalOverflow(page, name);
      await expect.poll(() => page.evaluate(() => [...document.images].every(image => image.complete))).toBe(true);
      await capture(page, `${name}-390-${theme}`);
    };

    test('the entry points, by voice and in writing', async ({ page }) => {
      const pages = [['today', '/#/m/today', 'Rowan'], ['question', QUESTION_ADDRESS, 'Sam'], ['team', '/#/m/team', 'Iris'],
        ['member', '/#/m/team/member/prs_iris', 'Iris']] as const;
      await mockStudio(page, { theme });
      for (const [name, address, person] of pages) {
        await page.goto(address);
        await expect(talkButton(page, new RegExp(`^Talk to ${person}`))).toBeEnabled();
        await shoot(page, `${name}-after`);
      }
      await page.route('**/api/projects/*/voice-conversation', route => route.fulfill({ json: { ...ON, keyStored: false } }));
      for (const [name, address, person] of pages) {
        await page.goto(address);
        await page.reload();
        await expect(talkButton(page, `Write to ${person}`)).toBeEnabled();
        await shoot(page, `${name}-write`);
      }
    });

    test('the states of a conversation', async ({ page }) => {
      const studio: Studio = await mockStudio(page, { theme });
      let session: (() => void) | undefined;
      await page.route('**/morning-round/voice-session', async route => {
        await new Promise<void>(resolve => { session = resolve; });
        await route.fallback();
      }, { times: 1 });
      await page.goto('/#/m/today');
      await talkButton(page, 'Talk to Rowan').tap();
      await expect(state(page)).toHaveText('Connecting');
      await shoot(page, 'talk-connecting');
      await expect.poll(() => !!session).toBe(true);
      session!();
      await expect(state(page)).toHaveText('Listening');
      await shoot(page, 'talk-listening');
      studio.say(hears('When should the websites move?'));
      await expect(state(page)).toHaveText('Thinking');
      await shoot(page, 'talk-thinking');
      studio.say(answers('Sam says Friday evening, because few people visit the websites then.', 6));
      await expect(state(page)).toHaveText('Speaking');
      await shoot(page, 'talk-speaking');
      studio.say({ serverContent: { interrupted: true } });
      studio.say(hears('How long does it take?'));
      studio.say(calls('look_up', { question: 'How long does the move of the websites take?' }));
      await expect(state(page)).toHaveText('Looking something up');
      await shoot(page, 'talk-looking-up');
      studio.finishLookup(LOOKUP);
      await expect(page.getByTestId('talk-lookup')).toContainText('Proven');
      await shoot(page, 'talk-found');
      studio.say(calls('propose_answer', { question: 1, answer: 'On Friday evening' }));
      await expect(page.getByTestId('talk-proposal')).toBeVisible();
      await shoot(page, 'talk-proposal');
      studio.say(calls('note', { kind: 'follow-up', text: 'Ask Sam who is there on Friday.' }));
      await page.getByTestId('talk-notes').scrollIntoViewIfNeeded();
      await shoot(page, 'talk-notes');
      studio.say({ serverContent: { turnComplete: true } });
      await page.getByTestId('talk-mute').tap();
      await expect(state(page)).toHaveText('Your microphone is off');
      await page.getByTestId('talk-state').scrollIntoViewIfNeeded();
      await shoot(page, 'talk-muted');
      await page.getByTestId('talk-end').tap();
      await expect(state(page)).toHaveText('Ended');
      await shoot(page, 'talk-ended');
    });

    test('a refused microphone, a locked screen, a problem, no wake lock and no conversation', async ({ page }) => {
      await mockStudio(page, { theme });
      await fakeWakeLock(page, 'refuses');
      await begin(page);
      await expect(page.getByTestId('talk-screen')).toBeVisible();
      await shoot(page, 'talk-no-wake-lock');
      await setVisible(page, false);
      await page.clock.fastForward(6000);
      await setVisible(page, true);
      await expect(page.getByTestId('talk-ending')).toBeVisible();
      await shoot(page, 'talk-screen-locked');
      await page.route('**/morning-round/voice-session', route => route.fulfill({ status: 502, json: { errorCode: 'voice-provider-failed', error: 'Google did not answer in time.' } }));
      await page.getByTestId('talk-again').tap();
      await expect(page.getByTestId('talk-problem')).toBeVisible();
      await shoot(page, 'talk-problem');
      await page.reload();
      await expect(page.getByTestId('mobile-state-empty')).toBeVisible();
      await shoot(page, 'talk-empty');
      await denyMicrophone(page);
      await page.goto('/#/m/today');
      await page.reload();
      await talkButton(page, 'Talk to Rowan').tap();
      await expect(page.getByTestId('talk-denied')).toBeVisible();
      await shoot(page, 'talk-refused');
    });
  });
}

test('the pictures that the visual review reads first', async ({ page }) => {
  const studio = await mockStudio(page);
  for (const theme of ['light', 'dark'] as const) {
    const shoot = async (name: string) => {
      await expectNoHorizontalOverflow(page, name);
      await capture(page, `${name}-390-${theme}`);
    };
    await setTheme(page, theme);
    await page.goto('/#/m/team');
    await page.reload();
    await expect(talkButton(page, 'Talk to Iris')).toBeEnabled();
    await expect.poll(() => page.evaluate(() => [...document.images].every(image => image.complete))).toBe(true);
    await shoot('01-team-row');
    await talkButton(page, 'Talk to Iris').tap();
    await expect(state(page)).toHaveText('Listening');
    studio.say(hears('How are the phone pages?'));
    studio.say(answers('They follow the design rules. One page still needs a check in dark.', 8));
    await expect(state(page)).toHaveText('Speaking');
    await shoot('02-talk-running');
    await setVisible(page, false);
    await setVisible(page, true);
    await expect(state(page)).toHaveText('Paused');
    await shoot('03-talk-paused');
    await page.getByTestId('talk-continue').tap();
    await expect(state(page), 'the answer goes on where it stopped').toHaveText('Speaking');
    await setVisible(page, false);
    await page.clock.fastForward(6000);
    await setVisible(page, true);
    await expect(page.getByTestId('talk-ending')).toBeVisible();
    await shoot('04-talk-ended');
  }
  // As VisualReviewScreenshotBundle orders them: pictures from before a change last, then by name.
  const folder = path.resolve(process.env.JOB_RESULTS_DIR?.trim() || 'test-results', 'mobile-talk');
  const read = readdirSync(folder).filter(name => name.endsWith('.png') && !/[-_.]before[-_.]/.test(name)).sort();
  expect(read.slice(0, FIRST.length)).toEqual(FIRST);
});

import { expect, test, type Page, type WebSocketRoute } from '@playwright/test';
import { readFileSync } from 'fs';
import * as path from 'path';
import { expectNoHorizontalOverflow, json, setTheme } from '../helpers/mobile-phone';
import {
  DESKTOP, PHONE, expectOnlyListedReads, expectOnlyListedRequests, expectTouchTargets, mockRound, openRound, roundCapture, type Traffic,
} from '../helpers/morning-round';

/**
 * AGT-5520: the Owner talks with a member of the morning round. The browser is
 * real, with its fake microphone and the CSP of the delivered shell; Google and
 * the Studio server are fakes. Screenshots at 1440 and 390 px in light and dark
 * go to `JOB_RESULTS_DIR/morning-round-voice/`.
 */

const MEMBER = '/#/apps/morning-round/fixture-project/quality-lead';
const TOKEN = 'auth_tokens/fixture-once';
const SETUP = { model: 'models/gemini-live-1' };
const QUESTION = 'Which of the two sign-in bugs blocks the next release?';
const RESULT = {
  spoken: 'FIX-31 blocks the release, FIX-32 does not.',
  text: 'FIX-31 blocks the release: it stops every sign-in with a second device.\nFIX-32 only shows a wrong text and has a workaround.',
  sources: ['FIX-31', 'FIX-32', 'docs/quality/sign-in.md'], mark: 'proven',
};
const capture = roundCapture('morning-round-voice');
/** The policy of the delivered shell, which the test server does not send. */
const SHELL_CSP = /Content-Security-Policy "([^"]+)"/.exec(
  readFileSync(path.resolve(__dirname, '../../../deploy/k8s/base/Caddyfile.frontend'), 'utf8'))![1];

type Message = Record<string, any>; // eslint-disable-line @typescript-eslint/no-explicit-any

interface Voice {
  traffic: Traffic;
  /** Requests and connections that leave Studio. */
  outside: string[];
  /** What the browser sent to Google, without its speech. */
  sent: Message[];
  /** Number of speech blocks Google got. */
  speech: () => number;
  closed: () => number | undefined;
  say: (content: object) => void;
  /** The body of the token request; null while nobody asked. */
  session: () => Message | null;
  lookup: { body: Message | null; stops: number; events: object[]; status: string };
}

/** The page with a fake voice server and a lookup that runs until `finish` or Stop. */
async function mockVoice(page: Page, setting: object = { enabled: true, keyStored: true, canEdit: true }): Promise<Voice> {
  const traffic = await mockRound(page, [], 'running');
  const outside: string[] = [];
  const sent: Message[] = [];
  const lookup: Voice['lookup'] = { body: null, stops: 0, status: 'running', events: [
    { type: 'step.started', seq: 1, stepId: 'lookup', label: 'Reading FIX-31' },
  ] };
  let socket: WebSocketRoute | null = null;
  let session: Message | null = null;
  let speech = 0;
  let closed: number | undefined;
  page.on('request', request => {
    const { hostname, protocol } = new URL(request.url());
    if (protocol.startsWith('http') && !['localhost', '127.0.0.1'].includes(hostname)) outside.push(request.url());
  });
  await page.route(url => url.pathname === '/', async route => {
    const response = await route.fetch();
    await route.fulfill({ response, headers: { ...response.headers(), 'content-security-policy': SHELL_CSP } });
  });
  await page.route('**/api/projects/*/voice-conversation', route => json(route, setting));
  await page.route('**/api/projects/*/morning-round/voice-session', route => {
    session = route.request().postDataJSON();
    return json(route, { token: TOKEN, expiresAt: '2026-12-28T08:25:00Z', setup: SETUP, lookupModel: 'claude-sonnet-5-5' });
  });
  await page.route('**/orchestrator-chat/lookups', route => {
    lookup.body = route.request().postDataJSON();
    return json(route, { contextKey: 'project:Fixture Project', turnId: 'L1', status: 'running' });
  });
  await page.route('**/orchestrator-chat/lookups/L1/events**', route => {
    const after = Number(new URL(route.request().url()).searchParams.get('after'));
    return json(route, { status: lookup.status, events: lookup.events.filter(event => (event as { seq: number }).seq > after) });
  });
  await page.route('**/orchestrator-chat/lookups/L1/stop', route => {
    lookup.stops++;
    lookup.status = 'stopped';
    lookup.events.push({ type: 'turn.stopped', seq: 9 });
    return json(route, { status: 'stopped' });
  });
  await page.routeWebSocket(/generativelanguage\.googleapis\.com/, ws => {
    outside.push(ws.url());
    socket = ws;
    ws.onMessage(data => {
      const message = JSON.parse(String(data)) as Message;
      if (message.realtimeInput?.audio) {
        speech++;
        return;
      }
      sent.push(message);
      // Google sends its messages as bytes.
      if (message.setup) ws.send(Buffer.from(JSON.stringify({ setupComplete: {} })));
    });
    ws.onClose(code => { closed = code; });
  });
  return {
    traffic, outside, sent, lookup, speech: () => speech, closed: () => closed, session: () => session,
    say: content => socket!.send(Buffer.from(JSON.stringify(content))),
  };
}

function finish(voice: Voice): void {
  voice.lookup.status = 'completed';
  voice.lookup.events.push({ type: 'turn.finished', seq: 9, lookup: RESULT });
}

const hears = (text: string) => ({ serverContent: { inputTranscription: { text } } });
const answers = (text: string) => ({ serverContent: { outputTranscription: { text }, modelTurn: { parts: [
  // 40 ms of a quiet tone.
  { inlineData: { mimeType: 'audio/pcm;rate=24000', data: Buffer.from(Int16Array.from({ length: 960 }, (_, at) => 800 * Math.sin(at / 9)).buffer).toString('base64') } },
] }, turnComplete: true } });
const asks = { toolCall: { functionCalls: [{ id: 'call-1', name: 'look_up', args: { question: QUESTION } }] } };
const writes = { toolCall: { functionCalls: [{ id: 'call-2', name: 'note', args: { kind: 'follow-up', text: 'Ask Sam about the workaround for FIX-32.' } }] } };

async function talk(page: Page): Promise<void> {
  await page.getByTestId('morning-round-talk').click();
  await expect(page.getByTestId('morning-round-voice-state')).toHaveText('Listening');
}

test.use({
  timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce',
  // The headless browser has no permission prompt; its fake one always agrees.
  launchOptions: { args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'] },
});

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('talk, a typed message, a lookup with result and sources, and a note', async ({ page }) => {
    const voice = await mockVoice(page);
    await openRound(page, MEMBER);
    expect(voice.outside, 'nothing leaves Studio before the click').toEqual([]);
    await talk(page);
    await expect(page.getByTestId('morning-round-end'), 'the keyboard stays in the conversation').toBeFocused();

    // The token opens the only connection, and the setup comes from the server.
    expect(voice.session()).toMatchObject({ instanceId: 'TMI-4', pageText: expect.stringContaining('Two new bugs since Thursday') });
    expect(voice.outside).toHaveLength(1);
    expect(new URL(voice.outside[0]).searchParams.get('access_token')).toBe(TOKEN);
    expect(voice.sent[0]).toEqual({ setup: SETUP });
    await expect.poll(voice.speech, 'the microphone is heard').toBeGreaterThan(5);

    voice.say(hears('How many bugs '));
    voice.say(hears('are open?'));
    voice.say(answers('Four bugs are open, two of them are new.'));
    const transcript = page.getByTestId('morning-round-transcript');
    await expect(transcript.locator('p')).toHaveText([/You\s*How many bugs are open\?/, /Jordan\s*Four bugs are open, two of them are new\./]);

    await page.getByTestId('morning-round-message').fill('Which one blocks the release?');
    await page.keyboard.press('Enter');
    await expect(transcript.locator('p').last()).toHaveText(/You\s*Which one blocks the release\?/);
    await expect(page.getByTestId('morning-round-message')).toHaveValue('');
    await expect.poll(() => voice.sent.at(-1)).toEqual({ realtimeInput: { text: 'Which one blocks the release?' } });

    voice.say(asks);
    const lookup = page.getByTestId('morning-round-lookup');
    await expect(lookup.getByTestId('morning-round-lookup-state')).toHaveText('Checking');
    await expect(lookup).toContainText(QUESTION);
    await expect(lookup.getByTestId('morning-round-lookup-step')).toHaveText('Reading FIX-31');
    await expect(lookup.getByTestId('morning-round-lookup-facts')).toHaveText(/^sonnet 5\.5, [1-9]\d* seconds?$/);
    expect(voice.lookup.body).toMatchObject({ question: QUESTION, recipient: { instanceId: 'TMI-4' }, place: { pageTitle: 'Morning round, Jordan, Quality lead' } });
    expect(voice.lookup.body!['recent'].at(-1)).toEqual({ role: 'user', text: 'Which one blocks the release?' });

    finish(voice);
    await expect(lookup.getByTestId('morning-round-lookup-state')).toHaveText('Proven');
    await expect(lookup.getByTestId('morning-round-lookup-text')).toContainText('it stops every sign-in with a second device');
    await expect(lookup.getByRole('link', { name: 'FIX-31' })).toHaveAttribute('href', /#\/tasks\/FIX-31$/);
    await expect(lookup.getByTestId('morning-round-lookup-sources')).toContainText('docs/quality/sign-in.md');
    await expect(lookup.getByTestId('morning-round-lookup-stop')).toHaveCount(0);
    await expect.poll(() => voice.sent.at(-1)).toEqual({ toolResponse: { functionResponses: [
      { id: 'call-1', name: 'look_up', response: { result: RESULT.spoken }, scheduling: 'WHEN_IDLE' },
    ] } });
    expect(JSON.stringify(voice.sent), 'the full answer stays in Studio').not.toContain('workaround');

    voice.say(writes);
    await expect(page.getByTestId('morning-round-notes').getByRole('listitem')).toHaveText(/Follow-up\s*Ask Sam about the workaround for FIX-32\./);
    await page.getByTestId('morning-round-notes-copy').click();
    await expect(page.getByTestId('morning-round-notes-copy')).toHaveText('Copied');

    await page.getByTestId('morning-round-mute').click();
    await expect(page.getByTestId('morning-round-voice-state')).toHaveText('Microphone muted');
    await expect(page.getByTestId('morning-round-mute')).toHaveText('Unmute');

    await page.getByTestId('morning-round-end').click();
    await expect(page.getByTestId('morning-round-talk')).toBeVisible();
    await expect.poll(voice.closed).toBe(1000);
    await expect(transcript, 'the conversation stays readable').toBeVisible();
    await expect(lookup).toBeVisible();
    expect(voice.outside).toHaveLength(1);
    expectOnlyListedRequests(voice.traffic);

    // The next member starts with an empty page.
    await page.getByTestId('morning-round-next').click();
    await expect(page.getByTestId('morning-round-talk')).toHaveText('Talk with Riley');
    await expect(transcript).toHaveCount(0);
    await expect(lookup).toHaveCount(0);
  });

  test('Stop ends a lookup, and leaving the page ends the conversation', async ({ page }) => {
    const voice = await mockVoice(page);
    await openRound(page, MEMBER);
    await talk(page);
    voice.say(asks);
    const lookup = page.getByTestId('morning-round-lookup');
    await lookup.getByTestId('morning-round-lookup-stop').click();
    await expect(lookup.getByTestId('morning-round-lookup-state')).toHaveText('Stopped');
    expect(voice.lookup.stops).toBe(1);
    await expect.poll(() => voice.sent.at(-1)?.['toolResponse']?.functionResponses[0]).toMatchObject({ id: 'call-1', scheduling: 'SILENT' });
    await expect(page.getByTestId('morning-round-voice-state')).toHaveText('Listening');

    await page.getByTestId('morning-round-nav-all').click();
    await expect(page.getByTestId('morning-round-begin')).toBeVisible();
    await expect.poll(voice.closed).toBe(1000);
    expectOnlyListedRequests(voice.traffic);
  });

  test('90 seconds of silence and ten minutes end the conversation', async ({ page }) => {
    const voice = await mockVoice(page);
    await openRound(page, MEMBER);
    await talk(page);
    await page.clock.fastForward(60_000);
    voice.say(hears('One moment.'));
    await expect(page.getByTestId('morning-round-transcript')).toContainText('One moment.');
    await page.clock.fastForward(60_000);
    await expect(page.getByTestId('morning-round-voice-state')).toHaveText('Listening');
    await page.clock.fastForward(31_000);
    await expect(page.getByTestId('morning-round-voice-ending')).toHaveText('The conversation ended after 90 seconds of silence.');
    await expect.poll(voice.closed).toBe(1000);
    await expect(page.getByTestId('morning-round-talk')).toBeVisible();

    await talk(page);
    for (let minute = 0; minute < 10; minute++) {
      voice.say(hears(`Minute ${minute}. `));
      await expect(page.getByTestId('morning-round-transcript')).toContainText(`Minute ${minute}.`);
      await page.clock.fastForward(60_000);
    }
    await expect(page.getByTestId('morning-round-voice-ending')).toHaveText('The conversation ended after ten minutes.');
  });

  for (const [name, setting] of [
    ['the setting is off', { enabled: false, keyStored: true, canEdit: true }],
    ['the person is not the Owner', { enabled: true, keyStored: true, canEdit: false }],
    ['the server does not know the setting', []],
  ] as const) {
    test(`without a conversation and a connection outside Studio while ${name}`, async ({ page }) => {
      const voice = await mockVoice(page, setting);
      const answered = page.waitForResponse('**/voice-conversation');
      await openRound(page, MEMBER);
      await answered;
      await expect(page.getByTestId('morning-round-behind')).toBeVisible();
      await expect(page.getByTestId('morning-round-voice')).toHaveCount(0);
      expect(voice.outside).toEqual([]);
      expectOnlyListedReads(voice.traffic);
    });
  }

  test('a denied microphone is named, and nobody is asked for a token or a connection', async ({ page }) => {
    const voice = await mockVoice(page);
    await page.addInitScript(() => {
      navigator.mediaDevices.getUserMedia = () => Promise.reject(new DOMException('Permission denied', 'NotAllowedError'));
    });
    await openRound(page, MEMBER);
    await page.getByTestId('morning-round-talk').click();
    await expect(page.getByTestId('morning-round-voice-problem')).toContainText('The microphone is not allowed.');
    await expect(page.getByTestId('morning-round-talk')).toBeVisible();
    expect(voice.session()).toBeNull();
    expect(voice.outside).toEqual([]);
    expectOnlyListedReads(voice.traffic);
    await capture(page, 'denied-1440--light');
  });

  test('without a key the page names its place and has no talk button', async ({ page }) => {
    const voice = await mockVoice(page, { enabled: true, keyStored: false, canEdit: true });
    await openRound(page, MEMBER);
    await expect(page.getByTestId('morning-round-voice-no-key')).toContainText('Store it in Settings, on the card Google Gemini.');
    await expect(page.getByRole('link', { name: 'Open Google Gemini' })).toHaveAttribute('href', /#\/workspace\/settings\/gemini$/);
    await expect(page.getByTestId('morning-round-talk')).toHaveCount(0);
    expect(voice.outside).toEqual([]);
    expectOnlyListedReads(voice.traffic);
  });
});

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`screenshots at ${width} px`, () => {
    test.use(options);

    for (const theme of ['light', 'dark'] as const) {
      test(`before, during and after a lookup in ${theme}`, async ({ page }) => {
        const voice = await mockVoice(page);
        await setTheme(page, theme);
        const shot = async (name: string, target: string) => {
          await expectNoHorizontalOverflow(page, `${name} ${width} px`);
          await expectTouchTargets(page, name);
          await page.getByTestId(target).evaluate(element => element.scrollIntoView({ block: 'start' }));
          await capture(page, `${name}-${width}--${theme}`);
        };
        await openRound(page, MEMBER);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await shot('ready', 'morning-round-voice');
        await talk(page);
        voice.say(hears('Which of the two new bugs blocks the release?'));
        voice.say(asks);
        await expect(page.getByTestId('morning-round-lookup-step')).toHaveText('Reading FIX-31');
        await page.clock.runFor(11_000);
        await shot('checking', 'morning-round-voice');
        finish(voice);
        await expect(page.getByTestId('morning-round-lookup-text')).toBeVisible({ timeout: 10_000 });
        voice.say(answers(RESULT.spoken));
        voice.say(writes);
        await expect(page.getByTestId('morning-round-notes')).toBeVisible();
        await shot('answered', 'morning-round-voice');
        await page.getByTestId('morning-round-end').click();
        await shot('ended', 'morning-round-voice');
      });
    }

    for (const theme of ['light', 'dark'] as const) {
      test(`missing key in ${theme}`, async ({ page }) => {
        await mockVoice(page, { enabled: true, keyStored: false, canEdit: true });
        await setTheme(page, theme);
        await openRound(page, MEMBER);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await page.getByTestId('morning-round-voice-no-key').evaluate(element => element.scrollIntoView({ block: 'center' }));
        await expectNoHorizontalOverflow(page, `missing key ${width} px`);
        await expectTouchTargets(page, 'missing key');
        await capture(page, `missing-key-${width}--${theme}`);
      });
    }
  });
}

import { expect, test, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import http from 'node:http';
import type { AddressInfo } from 'node:net';
import path from 'node:path';
import fs from 'node:fs';
import { PHONES, expectNoHorizontalOverflow, json, phoneCapture } from '../helpers/mobile-phone';

/**
 * AGT-5607: the player of the morning round. No Studio page holds it yet
 * (AGT-5609 places it), so the real components stand on the empty page of the
 * `round-player-mockup` app, which this spec builds itself. The route of the
 * spoken round is mocked and every sound is a short silent file. Screenshots at
 * 1440 and 390 px in light and dark go to `JOB_RESULTS_DIR/round-player/`.
 */

const FRONTEND = path.resolve(__dirname, '..', '..');
const DIST = path.join(FRONTEND, 'dist', 'round-player-mockup', 'browser');
const MIME: Record<string, string> = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.woff2': 'font/woff2' };
const capture = phoneCapture('round-player');

const TEAM = [
  ['cost-controller', 'TMI-6', 'Quinn', 'We used 64 percent of the weekly quota.'],
  ['chief-of-staff', 'TMI-1', 'Rowan', 'Two questions wait for you, and one of them holds the next release.'],
  ['release-manager', 'TMI-2', 'Casey', 'Nine deploys in seven days, one failed and was rolled back within four minutes.'],
  ['deployment-hosting', 'TMI-3', 'Sam', 'The demo server stopped after the update and does not start by itself.'],
  ['quality-lead', 'TMI-4', 'Jordan', 'Two new bugs since Thursday, both in the sign-in, and neither has a test yet.'],
  ['review-lead', 'TMI-5', 'Riley', 'A card waits seven hours for its review.'],
] as const;
const ORDER = ['Rowan', 'Casey', 'Sam', 'Jordan', 'Riley', 'Quinn'];
const MORE = ['The oldest one is from Saturday.', 'I looked at every open card this morning.', 'Nothing else needs you today.'];

/** Every part counts as 5 s for the plan; its file has `sound` seconds of silence. */
function speech(sound: number, state = 'ready') {
  return { state, members: TEAM.map(([roleId, instanceId, , text]) => ({
    instanceId, roleId, voice: 'calm', rate: 1, fixedParts: null,
    parts: [text, ...MORE].map((line, part) => ({ text: line, seconds: 5, levels: [40, 100, 100, 60], url: `/api/speech/${instanceId}-${part + 1}/${sound}.wav` })),
  })) };
}

function silence(seconds: number): Buffer {
  const samples = Math.round(8000 * seconds);
  const file = Buffer.alloc(44 + samples, 0x80);
  file.write('RIFF', 0); file.writeUInt32LE(36 + samples, 4); file.write('WAVEfmt ', 8); file.writeUInt32LE(16, 16);
  file.writeUInt16LE(1, 20); file.writeUInt16LE(1, 22); file.writeUInt32LE(8000, 24); file.writeUInt32LE(8000, 28);
  file.writeUInt16LE(1, 32); file.writeUInt16LE(8, 34); file.write('data', 36); file.writeUInt32LE(samples, 40);
  return file;
}

let server: http.Server;
let base: string;

test.beforeAll(async () => {
  test.setTimeout(300_000);
  execFileSync('npm', ['run', '-s', 'build:mockup:round'], { cwd: FRONTEND, stdio: 'pipe' });
  server = http.createServer((request, response) => {
    const name = decodeURIComponent((request.url ?? '/').split('?')[0]);
    const file = path.join(DIST, name === '/' ? 'index.html' : name);
    if (!fs.existsSync(file)) { response.writeHead(404).end(); return; }
    response.setHeader('Content-Type', MIME[path.extname(file)] ?? 'application/octet-stream');
    fs.createReadStream(file).pipe(response);
  });
  await new Promise<void>(resolve => server.listen(0, '127.0.0.1', resolve));
  base = `http://127.0.0.1:${(server.address() as AddressInfo).port}/`;
});
test.afterAll(() => new Promise<void>(resolve => { server.close(() => resolve()); }));

interface Heard { files: string[]; errors: string[]; reads: () => number }

/** Opens the page; `answer` is asked for every read of the spoken round. */
async function open(page: Page, answer: () => object, theme = 'light'): Promise<Heard> {
  const files: string[] = [];
  const errors: string[] = [];
  let reads = 0;
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
  await page.route('**/api/projects/Fixture%20Project/morning-round/speech', route => { reads++; return json(route, answer()); });
  await page.route('**/api/speech/**', route => {
    const [, part, seconds] = /speech\/(.+)\/([\d.]+)\.wav/.exec(route.request().url())!;
    if (files.at(-1) !== part) files.push(part);
    return route.fulfill({ contentType: 'audio/wav', body: silence(Number(seconds)) });
  });
  await page.addInitScript(value => {
    // Studio sets the theme on the document; the empty page has no theme service.
    document.addEventListener('DOMContentLoaded', () => document.documentElement.setAttribute('data-studio-theme', value));
    const started: HTMLMediaElement[] = [];
    const play = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function () {
      if (!started.includes(this)) started.push(this);
      return play.call(this);
    };
    Object.assign(window, { sounding: () => started.filter(sound => !sound.paused).length });
  }, theme);
  await page.goto(base);
  return { files, errors, reads: () => reads };
}

const sounding = (page: Page) => page.evaluate(() => (window as unknown as { sounding(): number }).sounding());
/** Notes every name and every marked word the round shows; a word can be too short for an assertion to see it. */
const record = (page: Page) => page.evaluate(() => {
  const seen = { names: [] as string[], words: [] as string[] };
  const add = (list: string[], text?: string | null) => { if (text && list.at(-1) !== text) list.push(text); };
  new MutationObserver(() => {
    const player = document.querySelector('[data-testid="round-player"]');
    add(seen.names, player?.querySelector('[data-testid="round-speaker-name"]')?.textContent);
    add(seen.words, player?.querySelector('[data-now]')?.textContent);
  }).observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true });
  Object.assign(window, { seen });
});
const seen = (page: Page) => page.evaluate(() => (window as unknown as { seen: { names: string[]; words: string[] } }).seen);
const progress = (page: Page, id: string) => page.getByTestId(`progress-${id}`).evaluate((bar: HTMLProgressElement) => bar.value);
const round = (page: Page) => page.getByTestId('round-player');
const total = async (page: Page) => (await page.getByTestId('round-clock').textContent())!.split(' of ')[1].trim();

async function slide(page: Page, value: number): Promise<void> {
  await page.getByTestId('round-time').fill(String(value));
}

test.describe('playing', () => {
  test.use({ viewport: { width: 1440, height: 900 } });

  test('plays all six in order, marks the words and ends', async ({ page }) => {
    const heard = await open(page, () => speech(0.4));
    await expect(page.getByTestId('round-time')).toHaveValue('75');
    // One part each and second parts for all: 6 x 10.35 + 5 x 0.7 = 65.6 s; a third for one: 70.95 s.
    await expect(page.getByTestId('round-play')).toHaveText(/Play the round\s+1:11/);
    expect(await sounding(page), 'no sound without a click').toBe(0);
    expect(heard.files).toEqual([]);
    await slide(page, 30);
    await record(page);
    await page.getByTestId('round-play').click();
    await expect(page.getByTestId('round-stop')).toBeVisible();
    await expect(page.getByTestId('round-play')).toBeVisible({ timeout: 30_000 });
    expect((await seen(page)).names).toEqual(ORDER);
    expect(heard.files).toEqual(['TMI-1-1', 'TMI-2-1', 'TMI-3-1', 'TMI-4-1', 'TMI-5-1', 'TMI-6-1']);
    expect(await progress(page, 'TMI-1')).toBe(1);

    // After the end the last member goes on with the next part.
    await round(page).getByTestId('round-more').click();
    await expect.poll(() => heard.files.at(-1)).toBe('TMI-6-2');
    await expect(round(page).getByTestId('round-speaker-text')).toContainText('The oldest one is from Saturday.');
    expect(heard.errors).toEqual([]);
  });

  test('the mark walks through the text with the sound', async ({ page }) => {
    await open(page, () => speech(3));
    await slide(page, 30);
    await record(page);
    await page.getByTestId('round-play').click();
    await expect(round(page).getByTestId('round-speaker-name')).toHaveText('Casey');
    const words = TEAM[1][3].split(' ');
    expect((await seen(page)).words.slice(0, words.length), 'every word once, in order').toEqual(words);
    expect(await progress(page, 'TMI-1')).toBe(1);
    await expect.poll(() => progress(page, 'TMI-2')).toBeGreaterThan(0.2);
    expect(await progress(page, 'TMI-3')).toBe(0);
  });

  test('next, stop, and one sound at a time', async ({ page }) => {
    const heard = await open(page, () => speech(20));
    await page.getByTestId('round-play').click();
    await page.getByTestId('round-next').click();
    await expect(round(page).getByTestId('round-speaker-name')).toHaveText('Casey');
    await expect.poll(() => sounding(page)).toBe(1);
    await page.getByTestId('round-stop').click();
    await expect(page.getByTestId('round-play')).toBeVisible();
    await expect(page.getByTestId('round-speaker-text')).toHaveCount(0);
    expect(await sounding(page)).toBe(0);

    // The member player takes the sound over from the round.
    await page.getByTestId('round-play').click();
    await page.getByTestId('member-play').click();
    await expect(page.getByTestId('round-play')).toBeVisible();
    await expect(page.getByTestId('member-player-TMI-4').getByTestId('round-speaker-name')).toHaveText('Jordan');
    await expect.poll(() => sounding(page)).toBe(1);

    await page.getByTestId('close-page').click();
    expect(await sounding(page), 'the sound stops with the page').toBe(0);
    expect(heard.errors).toEqual([]);
  });

  test('the slider changes the round while it plays, and the time is remembered', async ({ page }) => {
    const heard = await open(page, () => speech(20));
    await page.getByTestId('round-play').click();
    expect(await total(page)).toBe('1:11');
    await slide(page, 30);
    // One part each: 6 x 5 + 5 x 0.7 s.
    expect(await total(page)).toBe('0:34');
    await slide(page, 130);
    expect(await total(page)).toBe('2:10');
    await expect(round(page).getByTestId('round-speaker-name')).toHaveText('Rowan');
    await expect.poll(() => sounding(page)).toBe(1);
    expect(heard.files, 'the part goes on').toEqual(['TMI-1-1']);
    await slide(page, 45);
    await page.reload();
    await expect(page.getByTestId('round-time')).toHaveValue('45');
    await expect(page.getByTestId('round-time-value')).toHaveText('0:45');
  });

  test('shorter ends after the current part, tell me more adds one', async ({ page }) => {
    const heard = await open(page, () => speech(0.8));
    const player = page.getByTestId('member-player-TMI-4');
    await page.getByTestId('member-play').click();
    // Two parts are planned at 75 s.
    await player.getByTestId('round-shorter').click();
    await expect(player.getByTestId('round-shorter')).toHaveAttribute('aria-disabled', 'true');
    await expect(page.getByTestId('member-play')).toBeVisible();
    expect(heard.files).toEqual(['TMI-4-1']);
    await player.getByTestId('round-more').click();
    await player.getByTestId('round-more').click();
    await expect(page.getByTestId('member-play')).toBeVisible();
    expect(heard.files).toEqual(['TMI-4-1', 'TMI-4-2', 'TMI-4-3']);
  });

  test('works with the keyboard alone, and the focus stays', async ({ page }) => {
    await open(page, () => speech(20));
    await page.getByTestId('round-play').waitFor();
    await page.keyboard.press('Tab');
    await expect(page.getByTestId('round-play')).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('round-stop')).toBeFocused();
    await page.keyboard.press('Tab');
    await page.keyboard.press('Space');
    await expect(round(page).getByTestId('round-speaker-name')).toHaveText('Casey');
    await page.keyboard.press('Tab');
    await page.keyboard.press('ArrowLeft');
    await expect(page.getByTestId('round-time')).toHaveValue('70');
    await expect(page.getByRole('slider', { name: 'Time I have' })).toHaveAttribute('aria-valuetext', '1 minute 10 seconds');
    await page.keyboard.press('Tab');
    await page.keyboard.press('Enter');
    await expect(round(page).getByTestId('round-shorter')).toBeFocused();
    await expect(round(page).getByTestId('round-shorter')).toHaveAttribute('aria-disabled', 'true');
    await page.keyboard.press('Tab');
    await page.keyboard.press('Enter');
    await expect(round(page).getByTestId('round-shorter')).toHaveAttribute('aria-disabled', 'false');
  });

  test('says when the browser refuses the sound', async ({ page }) => {
    await open(page, () => speech(20));
    await page.evaluate(() => {
      const play = HTMLMediaElement.prototype.play;
      HTMLMediaElement.prototype.play = function () {
        HTMLMediaElement.prototype.play = play;
        return Promise.reject(new DOMException('refused', 'NotAllowedError'));
      };
    });
    await page.getByTestId('round-play').click();
    await expect(page.getByRole('alert')).toHaveText('The sound did not start. Click play again.');
    await page.getByTestId('round-play').click();
    await expect(page.getByRole('alert')).toHaveCount(0);
    await expect.poll(() => sounding(page)).toBe(1);
  });

  test('the picture grows with the voice by at most 2.5 percent, and not with reduced motion', async ({ page }) => {
    await open(page, () => speech(20));
    await page.getByTestId('round-play').click();
    const face = round(page).getByTestId('round-speaker-face');
    const scale = () => face.evaluate(image => image.getBoundingClientRect().width / (image as HTMLElement).offsetWidth);
    await expect.poll(scale).toBeCloseTo(1.01, 3);
    await expect.poll(scale).toBeCloseTo(1.025, 3);
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await expect.poll(scale).toBe(1);
  });
});

for (const [width, options] of [[1440, { viewport: { width: 1440, height: 900 } }], [390, { viewport: PHONES[0], hasTouch: true, isMobile: true }]] as const) {
  test.describe(`at ${width} px`, () => {
    test.use(options);

    for (const theme of ['light', 'dark']) {
      test(`states and pictures in ${theme}`, async ({ page }) => {
        let state = 'ready';
        const heard = await open(page, () => speech(6, state), theme);
        await expect(page.getByTestId('round-play')).toBeVisible();
        await capture(page, `ready-${width}--${theme}`);
        await page.getByTestId('round-play').click();
        await page.waitForFunction(() => {
          const words = [...document.querySelectorAll('[data-testid="round-speaker-text"] span')];
          return words.findIndex(word => word.hasAttribute('data-now')) >= 5;
        });
        await expectNoHorizontalOverflow(page, `speaking ${width} px`);
        await capture(page, `speaking-${width}--${theme}`);
        const low = await page.locator('app-round-player, app-member-player').locator('button, a, input').evaluateAll(controls => controls
          .filter(control => control.getBoundingClientRect().height < 44).map(control => control.textContent));
        expect(low, 'controls lower than 44 px').toEqual([]);

        for (const [next, words, link] of [
          ['off', 'The spoken round is switched off for this project.', '#/projects/fixture-project/settings'],
          ['no-key', 'Studio has no key for the voice service yet.', '#/workspace/settings'],
          ['limit', 'The limit for spoken text is reached.', null],
          ['preparing', 'The sound is being prepared.', null],
          ['none', 'There is nothing to play yet.', null],
        ] as const) {
          state = next;
          await page.reload();
          const notice = round(page).getByTestId(`round-notice-${next}`);
          await expect(notice).toContainText(words);
          await expect(page.getByTestId('round-play')).toHaveCount(0);
          await expect(round(page).getByTestId('round-text-TMI-1'), 'the text stays readable').toContainText('Two questions wait for you');
          if (link) await expect(notice.getByRole('link')).toHaveAttribute('href', link);
          else await expect(notice.getByRole('link')).toHaveCount(0);
          await expectNoHorizontalOverflow(page, `${next} ${width} px`);
          await capture(page, `${next}-${width}--${theme}`);
        }
        expect(heard.errors).toEqual([]);
      });
    }
  });
}

test('while the sound is prepared it is checked every ten seconds', async ({ page }) => {
  await page.clock.install();
  let state = 'preparing';
  const heard = await open(page, () => speech(1, state));
  await expect(round(page).getByTestId('round-notice-preparing')).toBeVisible();
  expect(heard.reads(), 'both players share one read').toBe(1);
  await page.clock.runFor(10_000);
  await expect.poll(heard.reads).toBe(2);
  state = 'ready';
  // A check that falls into an open request is left out, so the clock may need another turn.
  await expect(async () => {
    await page.clock.runFor(10_000);
    await expect(page.getByTestId('round-play')).toBeVisible({ timeout: 500 });
  }).toPass();
  const reads = heard.reads();
  await page.clock.runFor(30_000);
  expect(heard.reads(), 'no check once the sound is ready').toBe(reads);
});

/** The sound of the morning round for browser specs: silent files, and how many of them play. */
import type { Page } from '@playwright/test';

/** A WAV file with so many seconds of silence. */
export function silence(seconds: number): Buffer {
  const samples = Math.round(8000 * seconds);
  const file = Buffer.alloc(44 + samples, 0x80);
  file.write('RIFF', 0); file.writeUInt32LE(36 + samples, 4); file.write('WAVEfmt ', 8); file.writeUInt32LE(16, 16);
  file.writeUInt16LE(1, 20); file.writeUInt16LE(1, 22); file.writeUInt32LE(8000, 24); file.writeUInt32LE(8000, 28);
  file.writeUInt16LE(1, 32); file.writeUInt16LE(8, 34); file.write('data', 36); file.writeUInt32LE(samples, 40);
  return file;
}

/** Call it before the page opens; `sounding` then counts the sounds that play. */
export async function trackSound(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const started: HTMLMediaElement[] = [];
    const play = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function () {
      if (!started.includes(this)) started.push(this);
      return play.call(this);
    };
    Object.assign(window, { sounding: () => started.filter(sound => !sound.paused).length });
  });
}

export const sounding = (page: Page) => page.evaluate(() => (window as unknown as { sounding(): number }).sounding());

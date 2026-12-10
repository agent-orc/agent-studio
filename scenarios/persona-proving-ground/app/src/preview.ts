import { setTimeout as delay } from 'node:timers/promises';

export type Slide = {
  title: string;
  holdMs: number;
};

export type Pause = (milliseconds: number) => Promise<void>;

export async function play(
  slides: Slide[],
  show: (title: string) => void,
  pause: Pause = delay
): Promise<void> {
  for (const slide of slides) {
    if (!Number.isSafeInteger(slide.holdMs) || slide.holdMs < 0) {
      throw new Error('Slide duration must be a whole number of milliseconds.');
    }
    show(slide.title);
    await pause(slide.holdMs);
  }
}

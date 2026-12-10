import { play } from '../../src/preview.ts';
import type { Slide } from '../../src/preview.ts';

export async function rehearse(slides: Slide[]) {
  let position = 0;
  const cues: { title: string; at: number }[] = [];
  await play(slides, title => cues.push({ title, at: position }), async ms => {
    await new Promise<void>(resolve => setTimeout(resolve, ms));
    position += ms;
  });
  return { cues, end: position };
}

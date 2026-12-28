import { round } from '../../drawing/geometry';
import type { DrawingStyle } from '../models/people-style.model';
import { DARKEST, tonePrint, type Tones } from './tone-print';

/** One horizontal line for each run of equally dark places. */
function lines({ count, steps }: Tones): string[] {
  const paths = Array<string>(DARKEST + 1).fill('');
  const size = 200 / count;
  for (let row = 0; row < count; row++) {
    let start = 0;
    for (let column = 1; column <= count; column++) {
      const step = steps[row * count + start];
      if (column < count && steps[row * count + column] === step) continue;
      if (step) {
        paths[step] +=
          `M${round(start * size)} ${round((row + 0.5) * size)}h${round((column - start) * size)}`;
      }
      start = column;
    }
  }
  return paths;
}

export const ENGRAVING: DrawingStyle = {
  name: 'Engraving',
  description: 'Lines like on a banknote.',
  draw: (face, style, colours) =>
    tonePrint(face, style, colours, {
      paths: lines,
      lineWidth: 0.95,
      flatEnds: true,
      tinted: style.colour > 60,
    }),
  canBeHandDrawn: false,
};

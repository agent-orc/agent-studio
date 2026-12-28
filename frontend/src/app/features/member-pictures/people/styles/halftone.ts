import { round } from '../../drawing/geometry';
import type { DrawingStyle } from '../models/people-style.model';
import { DARKEST, tonePrint, type Tones } from './tone-print';

/** A dot at every second place, moved by one place in each row. */
function dots({ count, steps }: Tones): string[] {
  const paths = Array<string>(DARKEST + 1).fill('');
  const size = 200 / count;
  for (let row = 0; row < count; row++) {
    for (let column = row % 2; column < count; column += 2) {
      const step = steps[row * count + column];
      if (step) paths[step] += `M${round((column + 0.5) * size)} ${round((row + 0.5) * size)}h.1`;
    }
  }
  return paths;
}

export const HALFTONE: DrawingStyle = {
  name: 'Halftone',
  description: 'Newspaper dots in two colours.',
  draw: (face, style, colours) =>
    tonePrint(face, style, colours, { paths: dots, lineWidth: 1.75, tinted: true }),
  canBeHandDrawn: false,
};

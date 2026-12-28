import type { Face } from '../models/face.model';
import type { PeopleStyle } from '../models/people-style.model';
import { mapPoints } from './path';

/** What the parts of one figure have in common. */
export interface FigureContext {
  readonly face: Face;
  readonly isAnimal: boolean;
  /** Whether small parts such as shades and glints are drawn. */
  readonly detailed: boolean;
  /** Half the width of the head. */
  readonly headWidth: number;
  readonly headPath: string;
  readonly headShadePath: string;
  /** Moves a path that was drawn for the middle head to the proportions of this head. */
  readonly fit: (path: string) => string;
  /** The horizontal places of the two eyes and their common height. */
  readonly leftEye: number;
  readonly rightEye: number;
  readonly eyeLine: number;
  readonly eyeSize: number;
}

export function figureContext(face: Face, style: PeopleStyle): FigureContext {
  const w = 33 + face.width * 10;
  const bottom = 138 + face.length * 16;
  const top = 46 - face.length * 8;
  const left = 100 - w;
  const right = 100 + w;
  const chin = w * (0.35 + face.chin * 0.42);
  const jaw = 104 + (bottom - 104) * (0.42 + 0.4 * face.chin);
  const eyeOffset = 12 + face.eyeDistance * 4;
  return {
    face,
    isAnimal: style.drawing === 'Animals',
    detailed: style.detail > 40,
    headWidth: w,
    headPath:
      `M${left} 86C${left} ${top + 14} ${100 - w * 0.6} ${top} 100 ${top}` +
      `C${100 + w * 0.6} ${top} ${right} ${top + 14} ${right} 86L${right} 104` +
      `C${right} ${jaw} ${100 + chin} ${bottom} 100 ${bottom}` +
      `C${100 - chin} ${bottom} ${left} ${jaw} ${left} 104Z`,
    headShadePath:
      `M100 ${top}C${100 + w * 0.6} ${top} ${right} ${top + 14} ${right} 86L${right} 104` +
      `C${right} ${jaw} ${100 + chin} ${bottom} 100 ${bottom}` +
      `C${100 + chin * 0.8} ${bottom - 6} ${100 + w * 0.62} ${jaw - 4} ${100 + w * 0.62} 100` +
      `C${100 + w * 0.62} 76 ${100 + w * 0.5} 58 100 ${top}Z`,
    fit: (path) =>
      mapPoints(path, (x, y) => [
        100 + ((x - 100) * w) / 38,
        y < 88
          ? 88 - ((88 - y) * (88 - top)) / 46
          : y > 104 && y < 158
            ? 104 + ((y - 104) * (bottom - 104)) / 42
            : y,
      ]),
    leftEye: 100 - eyeOffset,
    rightEye: 100 + eyeOffset,
    eyeLine: 98,
    eyeSize: 1 + ((style.roundness - 30) / 100) * 0.22,
  };
}

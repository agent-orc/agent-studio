import { circle, polygon } from '../../drawing/geometry';
import { fill, line } from '../../drawing/shapes';
import type { PictureShape } from '../../models/member-picture.model';
import type { BackgroundName } from '../models/people-style.model';
import { lighter } from './oklab';
import { FULL_AREA } from './path';

export const BACKGROUNDS: readonly BackgroundName[] = [
  'Plain',
  'Circle',
  'Arch',
  'Stripes',
  'Dots',
  'None',
];

interface BackgroundColours {
  readonly background: string;
  readonly backgroundDark: string;
}

/** The shapes behind a face. The first one covers the whole area. */
export function backgroundShapes(
  name: BackgroundName,
  { background, backgroundDark }: BackgroundColours,
  empty = '#ffffff',
): PictureShape[] {
  switch (name) {
    case 'None':
      return [fill(FULL_AREA, empty)];
    case 'Circle':
      return [fill(FULL_AREA, lighter(background, 0.62)), fill(circle(100, 104, 86), background)];
    case 'Arch':
      return [
        fill(FULL_AREA, lighter(background, 0.62)),
        fill('M22 200L22 96C22 50 56 18 100 18C144 18 178 50 178 96L178 200Z', background),
      ];
    case 'Stripes':
      return [fill(FULL_AREA, background), fill(stripes(), backgroundDark, 0.4)];
    case 'Dots':
      return [fill(FULL_AREA, background), line(dots(), backgroundDark, 6, 0.6)];
    case 'Plain':
      return [fill(FULL_AREA, background)];
  }
}

const stripes = (): string =>
  [-40, 10, 60, 110, 160, 210]
    .map((x) =>
      polygon([
        [x, 0],
        [x + 22, 0],
        [x - 18, 200],
        [x - 40, 200],
      ]),
    )
    .join('');

function dots(): string {
  let path = '';
  for (let y = 10; y < 200; y += 20) {
    for (let x = (y / 10) % 4 > 1 ? 20 : 10; x < 200; x += 20) path += `M${x} ${y}h.1`;
  }
  return path;
}

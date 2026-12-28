import { round } from '../../drawing/geometry';
import { fill, line } from '../../drawing/shapes';
import type { PictureShape } from '../../models/member-picture.model';
import { FACE_FEATURES } from '../face/options';
import type { Face } from '../models/face.model';
import type { PeopleStyle } from '../models/people-style.model';
import { flatFigure } from './flat';
import { backgroundShapes } from '../drawing/background';
import { figureParts } from '../drawing/figure';
import { darker, lighter, luminance, mix } from '../drawing/oklab';
import { isFilled, type Part, type PartArea } from '../drawing/parts';
import { FULL_AREA } from '../drawing/path';
import { rasterise } from '../drawing/raster';
import { roleColours, type ColourRole, type RoleColours } from '../drawing/role-colours';

/** How dark a face is on a square grid. */
export interface Tones {
  /** Places on each side of the grid. */
  readonly count: number;
  /** The darkness of each place from 0 for paper to `DARKEST`, row by row. */
  readonly steps: readonly number[];
}

export const DARKEST = 6;
const TINTED = new Set<ColourRole>(['cloth', 'hair', 'headwear', 'accent']);
const ON_TOP = new Set<PartArea>(['eye', 'mouth', 'teeth', 'glasses', 'brow', 'nose']);
const PAPER_COLOURED = new Set<ColourRole>(['white', 'furLight', 'lipLight']);

interface TonePrint {
  /** The path for each step of darkness. The first one stays empty. */
  readonly paths: (tones: Tones) => readonly string[];
  readonly lineWidth: number;
  readonly flatEnds?: true;
  readonly tinted: boolean;
}

/** Prints a face in one ink, whose lines or dots grow with the darkness of the picture. */
export function tonePrint(
  face: Face,
  style: PeopleStyle,
  colours: RoleColours,
  { paths, lineWidth, flatEnds, tinted }: TonePrint,
): PictureShape[] {
  const count = 34 + Math.round((style.detail / 100) * 26);
  const paper = lighter(colours.background, 0.45);
  const ink = darker(colours.cloth, 0.4);
  const darkInk = darker(ink, 0.35);
  const width = lineWidth * (200 / count) * (0.75 + style.line / 180);
  const parts = figureParts(face, { ...style, detail: 30 });
  const colourOnTop = (role: ColourRole) => (PAPER_COLOURED.has(role) ? paper : darkInk);
  return [
    ...backgroundShapes(
      style.background === 'Dots' ? 'Plain' : style.background,
      { background: paper, backgroundDark: colours.background },
      paper,
    ),
    ...(tinted ? parts : [])
      .filter(isFilled)
      .filter((part) => TINTED.has(part.fill))
      .map((part) =>
        fill(part.path, part.fill === 'cloth' ? colours.backgroundDark : colours.accent, 0.55),
      ),
    ...paths(measureTones(face, style, count)).flatMap((path, step): PictureShape[] =>
      path
        ? [{ ...line(path, ink, round(Math.max(0.4, (width * step) / DARKEST))), flatEnds }]
        : [],
    ),
    ...parts
      .filter((part) => ON_TOP.has(part.area) && !isSolidNose(part))
      .map((part) =>
        isFilled(part)
          ? fill(part.path, colourOnTop(part.fill), part.opacity)
          : line(part.path, colourOnTop(part.line), part.width * 0.85, part.opacity),
      ),
  ];
}

const isSolidNose = (part: Part): boolean => part.area === 'nose' && isFilled(part);

function measureTones(face: Face, style: PeopleStyle, count: number): Tones {
  const plain = roleColours(face, { ...style, colour: 50, contrast: 50 });
  // Every skin becomes light paper here, so that the features stay readable on dark skin.
  const skinIndex = FACE_FEATURES.skin.indexOf(face.skin);
  const skin = mix(plain.skin, '#ffffff', 0.25 + skinIndex * 0.045);
  const figure = flatFigure(
    face,
    { ...style, detail: 60, line: 90 },
    {
      ...plain,
      skin,
      skinShade: darker(skin, 0.3),
      fur: lighter(plain.fur, 0.35),
      lipLight: '#ffffff',
    },
  );
  const pixels = rasterise([fill(FULL_AREA, '#ffffff'), ...figure], count);
  const strength = 1.05 + style.contrast / 90;
  const steps = Array.from({ length: count * count }, (_, i) => {
    const light = luminance(pixels[i * 3], pixels[i * 3 + 1], pixels[i * 3 + 2]);
    const darkness = Math.min(1, Math.max(0, (1 - Math.sqrt(light)) * strength));
    return Math.round(darkness * DARKEST);
  });
  return { count, steps };
}

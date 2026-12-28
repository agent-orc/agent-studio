import { fill, line } from '../../drawing/shapes';
import { backgroundShapes } from '../drawing/background';
import { figureParts } from '../drawing/figure';
import { darker, lighter, mix } from '../drawing/oklab';
import { isFilled, type PartArea } from '../drawing/parts';
import type { ColourRole } from '../drawing/role-colours';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';

const SMALL = new Set<PartArea>(['eye', 'nose', 'mouth', 'glasses']);
const INKED = new Set<ColourRole>([
  'hair',
  'cloth',
  'clothDark',
  'ink',
  'frame',
  'device',
  'brow',
  'lip',
  'throat',
  'headwear',
  'headwearDark',
  'furDark',
  'accent',
  'accentDark',
  'iris',
]);
const TINTED = new Set<ColourRole>(['hair', 'clothDark', 'headwear', 'accent']);

const draw: DrawFace = (face, style, colours) => {
  const paper = style.background === 'None' ? '#ffffff' : lighter(colours.background, 0.7);
  const width = 1.6 + style.line / 22;
  const ink = darker(colours.cloth, 0.35);
  const parts = figureParts(face, { ...style, detail: 30 });
  return [
    ...backgroundShapes(style.background, {
      background: paper,
      backgroundDark: colours.background,
    }),
    ...parts
      .filter(({ opacity }) => !opacity || opacity >= 0.6)
      .flatMap((part) => {
        if (!isFilled(part)) {
          const colour = part.line === 'lipLight' ? paper : ink;
          return [line(part.path, colour, Math.max(width, part.width * 0.75))];
        }
        if (SMALL.has(part.area) && INKED.has(part.fill)) return [fill(part.path, ink)];
        const tinted = style.detail > 55 && TINTED.has(part.fill);
        const inside = tinted ? mix(colours[part.fill], paper, 0.15) : paper;
        return [
          fill(part.path, part.fill === 'white' ? '#ffffff' : inside),
          line(part.path, ink, width),
        ];
      }),
  ];
};

export const LINE: DrawingStyle = {
  name: 'Line',
  description: 'Ink on paper with little colour.',
  draw,
  canBeHandDrawn: true,
};

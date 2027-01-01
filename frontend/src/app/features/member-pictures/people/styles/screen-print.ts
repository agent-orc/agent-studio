import { fill, line } from '../../drawing/shapes';
import { backgroundShapes } from '../drawing/background';
import { figureParts } from '../drawing/figure';
import { darker, lighter } from '../drawing/oklab';
import { isFilled } from '../drawing/parts';
import { mapPoints } from '../drawing/path';
import type { ColourRole } from '../drawing/role-colours';
import type { Face } from '../models/face.model';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';

const SHIFTED = new Set<ColourRole>(['skin', 'cloth', 'hair', 'fur', 'headwear']);
const LIGHT_HAIR = new Set<Face['hairColour']>(['Blond', 'Light blond', 'Silver', 'White']);

const draw: DrawFace = (face, style, colours) => {
  const paper = lighter(colours.background, 0.55);
  const middle = colours.backgroundDark;
  const dark = darker(colours.cloth, 0.25);
  const { accent } = colours;
  const inks: Partial<Record<ColourRole, string>> = {
    skin: paper,
    skinShade: middle,
    light: paper,
    white: paper,
    cheek: accent,
    fur: middle,
    furLight: paper,
    gold: accent,
    accent,
    accentDark: accent,
    headwear: accent,
    headwearDark: accent,
    freckle: accent,
    beak: accent,
    lipLight: paper,
    hair: LIGHT_HAIR.has(face.hairColour) ? middle : dark,
    hairShine: middle,
  };
  const shift = 1 + style.handDrawn / 16 + style.line / 40;
  return [
    ...backgroundShapes(style.background, colours),
    ...figureParts(face, style).flatMap((part) => {
      if (!isFilled(part)) {
        return [line(part.path, inks[part.line] ?? dark, part.width * 1.1, part.opacity)];
      }
      const path = SHIFTED.has(part.fill)
        ? mapPoints(part.path, (x, y) => [x + shift, y + shift * 0.6])
        : part.path;
      const area = fill(path, inks[part.fill] ?? dark, part.opacity);
      return part.area === 'head' ? [area, line(part.path, dark, 1.6 + style.line / 60)] : [area];
    }),
  ];
};

export const SCREEN_PRINT: DrawingStyle = {
  name: 'Screen print',
  description: 'Three colours, printed slightly out of place.',
  draw,
  canBeHandDrawn: true,
};

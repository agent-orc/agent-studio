import { fill, line } from '../../drawing/shapes';
import type { PictureShape } from '../../models/member-picture.model';
import { backgroundShapes } from '../drawing/background';
import { figureParts } from '../drawing/figure';
import { isFilled } from '../drawing/parts';
import type { RoleColours } from '../drawing/role-colours';
import type { Face } from '../models/face.model';
import type { DrawFace, DrawingStyle, PeopleStyle } from '../models/people-style.model';

/** A flat figure without a background. */
export const flatFigure = (face: Face, style: PeopleStyle, colours: RoleColours): PictureShape[] =>
  figureParts(face, style).map((part) =>
    isFilled(part)
      ? fill(part.path, colours[part.fill], part.opacity)
      : line(part.path, colours[part.line], part.width * (0.7 + style.line / 150), part.opacity),
  );

export const drawFlat: DrawFace = (face, style, colours) => [
  ...backgroundShapes(style.background, colours),
  ...flatFigure(face, style, colours),
];

export const FLAT: DrawingStyle = {
  name: 'Flat',
  description: 'Calm areas of colour, like the portraits of today.',
  draw: drawFlat,
  canBeHandDrawn: true,
};

import { randomFromText } from '../../drawing/geometry';
import type { PictureShape } from '../../models/member-picture.model';
import { checkedFace, faceKey } from '../face/face-recipe';
import type { Face } from '../models/face.model';
import type { PeopleStyle } from '../models/people-style.model';
import { DRAWING_STYLES } from '../styles/drawing-styles';
import { BACKGROUNDS } from './background';
import { PALETTES } from './palettes';
import { FULL_AREA, mapPoints } from './path';
import { roleColours } from './role-colours';

/** The names of the six sliders, in display order. Each goes from 0 to 100. */
export const STYLE_SLIDERS = [
  'line',
  'roundness',
  'colour',
  'contrast',
  'detail',
  'handDrawn',
] as const;

/** The shapes of a face in a style, from back to front. */
export function faceShapes(givenFace: Face, style: PeopleStyle): readonly PictureShape[] {
  const face = checkedFace(givenFace);
  const drawing = DRAWING_STYLES.find(({ name }) => name === style.drawing);
  if (!drawing) throw new RangeError(`Unknown drawing: ${style.drawing}`);
  checkStyle(style);
  const shapes = drawing.draw(face, style, roleColours(face, style));
  return drawing.canBeHandDrawn && style.handDrawn > 4
    ? unsteady(shapes, face, style.handDrawn)
    : shapes;
}

function checkStyle(style: PeopleStyle): void {
  if (!PALETTES.some(({ name }) => name === style.palette)) {
    throw new RangeError(`Unknown palette: ${style.palette}`);
  }
  if (!BACKGROUNDS.includes(style.background)) {
    throw new RangeError(`Unknown background: ${style.background}`);
  }
  for (const slider of STYLE_SLIDERS) {
    if (!(style[slider] >= 0 && style[slider] <= 100)) {
      throw new RangeError(`${slider} is not between 0 and 100: ${style[slider]}`);
    }
  }
}

/** Moves all points in slow waves, like a hand that is not quite steady. */
function unsteady(
  shapes: readonly PictureShape[],
  face: Face,
  handDrawn: number,
): readonly PictureShape[] {
  const random = randomFromText(faceKey(face));
  const [a, b, c, d] = [random() * 9, random() * 9, random() * 9, random() * 9];
  const large = (handDrawn / 100) * 4.2;
  const small = large * 0.4;
  const move = (path: string) =>
    mapPoints(path, (x, y) => [
      x + large * Math.sin(y / 11 + a + x / 37) + small * Math.sin(y / 4.7 + b),
      y + large * Math.sin(x / 12 + c + y / 31) + small * Math.cos(x / 5.1 + d),
    ]);
  return shapes.map((shape) =>
    shape.path === FULL_AREA ? shape : { ...shape, path: move(shape.path) },
  );
}

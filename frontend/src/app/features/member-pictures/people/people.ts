/**
 * The set `people`: faces made from features (who) and a style for the whole team (how).
 * `loadPeople` in `../lazy` loads it when the set is opened.
 */
import { round } from '../drawing/geometry';
import { shapeToSvg } from '../drawing/shapes';
import { BACKGROUNDS } from './drawing/background';
import { faceShapes, STYLE_SLIDERS } from './drawing/face-shapes';
import { PALETTES } from './drawing/palettes';
import { FULL_AREA, shortNumbers } from './drawing/path';
import type { Face } from './models/face.model';
import type { PeopleStyle } from './models/people-style.model';
import { DRAWING_STYLES } from './styles/drawing-styles';

export { DEFAULT_FACES } from './face/default-faces';
export { faceFromRecipe, faceRecipe } from './face/face-recipe';
export { COLOUR_PLACES, FACE_FEATURES, FACE_PROPORTIONS } from './face/options';
export { randomFace } from './face/random-face';
export { tellApart, tellPicturesApart } from './tell-apart';

/** What a style can be made of, in display order. Each slider goes from 0 to 100. */
export const STYLE_CHOICES = {
  drawings: DRAWING_STYLES.map(({ name, description }) => ({ name, description })),
  palettes: PALETTES.map(({ name }) => name),
  backgrounds: BACKGROUNDS,
  sliders: STYLE_SLIDERS,
} as const;

export const DEFAULT_STYLE: PeopleStyle = {
  drawing: 'Flat',
  palette: 'Studio',
  background: 'Plain',
  line: 45,
  roundness: 30,
  colour: 50,
  contrast: 50,
  detail: 60,
  handDrawn: 0,
};

/**
 * Returns the SVG text of a face in a style. The same input always gives the same text.
 * Throws a RangeError for a feature or a style value that is not offered above.
 */
export function draw(face: Face, style: PeopleStyle): string {
  const shapes = faceShapes(face, style).map((shape) =>
    shape.path === FULL_AREA
      ? `<rect width="200" height="200" fill="${shape.fill}"/>`
      : shapeToSvg({
          ...shape,
          path: shortNumbers(shape.path),
          strokeWidth: shape.strokeWidth && round(shape.strokeWidth),
        }),
  );
  return (
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 200" aria-hidden="true">' +
    `${shapes.join('')}</svg>`
  );
}

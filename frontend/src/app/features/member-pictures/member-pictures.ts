import { PICTURE_COLOURS } from './drawing/colours';
import { box } from './drawing/geometry';
import { fill, shapeToSvg } from './drawing/shapes';
import type { MemberPicture, MemberPictureRecipe, PictureShape } from './models/member-picture.model';
import { ANIMALS } from './sets/animals';
import { BIRDS } from './sets/birds';
import { FLOWERS } from './sets/flowers';
import { PATTERNS } from './sets/patterns';
import { TOYS } from './sets/toys';

const SETS: readonly { readonly name: string; readonly pictures: readonly MemberPicture[] }[] = [
  { name: 'flowers', pictures: FLOWERS },
  { name: 'birds', pictures: BIRDS },
  { name: 'animals', pictures: ANIMALS },
  { name: 'toys', pictures: TOYS },
  { name: 'patterns', pictures: PATTERNS },
];

/** The sets with the names of their pictures, in display order. */
export const memberPictureSets: readonly {
  readonly set: string;
  readonly pictures: readonly string[];
}[] = SETS.map(({ name, pictures }) => ({
  set: name,
  pictures: pictures.map((picture) => picture.name),
}));

/** The names of the colours, in display order. */
export const memberPictureColours: readonly string[] = PICTURE_COLOURS.map(({ name }) => name);

/**
 * Returns the SVG text of a picture. The same names always give the same text.
 * Throws a RangeError for a name that is not in the lists above.
 */
export function draw(set: string, picture: string, colour: string): string {
  const { shapes, tones } = parts(set, picture, colour);
  return (
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 200" aria-hidden="true">' +
    `<rect width="200" height="200" fill="${tones.background}"/>` +
    `${shapes(tones).map(shapeToSvg).join('')}</svg>`
  );
}

export const drawRecipe = ({ set, picture, colour }: MemberPictureRecipe): string =>
  draw(set, picture, colour);

/** The shapes of a picture from back to front, with its background, to compare it with others. */
export function recipeShapes({ set, picture, colour }: MemberPictureRecipe): readonly PictureShape[] {
  const { shapes, tones } = parts(set, picture, colour);
  return [fill(box(0, 0, 200, 200), tones.background), ...shapes(tones)];
}

function parts(set: string, picture: string, colour: string) {
  const { pictures } = byName(SETS, set, 'set');
  const { shapes } = byName(pictures, picture, `picture in ${set}`);
  return { shapes, tones: byName(PICTURE_COLOURS, colour, 'colour') };
}

function byName<T extends { readonly name: string }>(
  items: readonly T[],
  name: string,
  kind: string,
): T {
  const item = items.find((candidate) => candidate.name === name);
  if (!item) throw new RangeError(`Unknown ${kind}: ${name}`);
  return item;
}

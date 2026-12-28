import { polygon, randomFromText } from '../../drawing/geometry';
import { fill, line } from '../../drawing/shapes';
import type { PictureShape } from '../../models/member-picture.model';
import { figureParts } from '../drawing/figure';
import { rgbToHex } from '../drawing/oklab';
import { isFilled, type PartArea } from '../drawing/parts';
import { rasterise } from '../drawing/raster';
import { faceKey } from '../face/face-recipe';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';
import { drawFlat } from './flat';

type Corner = readonly [x: number, y: number];

interface Triangle {
  readonly path: string;
  readonly rgb: readonly number[];
}

const SAMPLES = 50;
/** Each colour needs a path of its own. This limit keeps the finest picture below 32 KB. */
const MOST_COLOURS = 140;
const ON_TOP = new Set<PartArea>(['eye', 'glasses', 'mouth', 'brow', 'nose', 'teeth']);

const draw: DrawFace = (face, style, colours) => {
  const count = 11 + Math.round(style.detail / 20);
  const random = randomFromText(faceKey(face) + count);
  const pixels = rasterise(drawFlat(face, { ...style, detail: 60 }, colours), SAMPLES);
  const corners = shiftedCorners(count, random);
  const triangles: Triangle[] = [];
  const addTriangle = (a: Corner, b: Corner, c: Corner) => {
    const column = sampleAt((a[0] + b[0] + c[0]) / 3);
    const row = sampleAt((a[1] + b[1] + c[1]) / 3);
    const at = (row * SAMPLES + column) * 3;
    const light = 1 + (random() - 0.45) * (0.1 + style.contrast / 500);
    const rgb = [0, 1, 2].map((part) => Math.min(255, pixels[at + part] * light));
    triangles.push({ path: polygon([a, b, c]), rgb });
  };
  for (let row = 0; row < count; row++) {
    for (let column = 0; column < count; column++) {
      const at = row * (count + 1) + column;
      const [a, b] = [corners[at], corners[at + 1]];
      const [c, d] = [corners[at + count + 1], corners[at + count + 2]];
      if (random() < 0.5) {
        addTriangle(a, b, c);
        addTriangle(b, d, c);
      } else {
        addTriangle(a, b, d);
        addTriangle(a, d, c);
      }
    }
  }
  return [
    ...[...pathsByColour(triangles)].map(
      // The thin line in the same colour closes the gaps between the triangles.
      ([colour, path]): PictureShape => ({ path, fill: colour, stroke: colour, strokeWidth: 0.8 }),
    ),
    ...figureParts(face, { ...style, detail: 30 })
      .filter(({ area }) => ON_TOP.has(area))
      .map((part) =>
        isFilled(part)
          ? fill(part.path, colours[part.fill], part.opacity)
          : line(part.path, colours[part.line], part.width, part.opacity),
      ),
  ];
};

/** Joins the triangles of each colour. Coarser colour steps apply when there are too many. */
function pathsByColour(triangles: readonly Triangle[], step = 10): Map<string, string> {
  const paths = new Map<string, string>();
  for (const { path, rgb } of triangles) {
    const colour = rgbToHex(rgb.map((part) => Math.min(255, Math.round(part / step) * step)));
    paths.set(colour, (paths.get(colour) ?? '') + path);
  }
  return paths.size > MOST_COLOURS ? pathsByColour(triangles, step + 5) : paths;
}

const sampleAt = (place: number): number =>
  Math.min(SAMPLES - 1, Math.floor((place / 200) * SAMPLES));

/** The corners of a grid, moved a little except at the edge of the picture. */
function shiftedCorners(count: number, random: () => number): Corner[] {
  const size = 200 / count;
  const place = (index: number) =>
    Math.round(index * size + (index && index < count ? (random() - 0.5) * size * 0.5 : 0));
  const corners: Corner[] = [];
  for (let row = 0; row <= count; row++) {
    for (let column = 0; column <= count; column++) corners.push([place(column), place(row)]);
  }
  return corners;
}

export const FACETS: DrawingStyle = {
  name: 'Facets',
  description: 'Folded from triangles.',
  draw,
  canBeHandDrawn: false,
};

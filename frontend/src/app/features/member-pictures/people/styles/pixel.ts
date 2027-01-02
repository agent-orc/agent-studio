import type { PictureShape } from '../../models/member-picture.model';
import { hexToRgb } from '../drawing/oklab';
import { rasterise } from '../drawing/raster';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';
import { drawFlat } from './flat';

const squaresPerSide = (detail: number): number => (detail < 34 ? 20 : detail < 67 ? 25 : 40);

const draw: DrawFace = (face, style, colours) => {
  const count = squaresPerSide(style.detail);
  const shapes = drawFlat(
    face,
    {
      ...style,
      detail: 20,
      line: 100,
      background: style.background === 'Dots' ? 'Plain' : style.background,
    },
    colours,
  );
  const palette = [...new Set(shapes.flatMap(({ fill, stroke }) => fill ?? stroke ?? []))];
  const squares = nearestColours(rasterise(shapes, count), palette);
  const paths = new Map<string, string>();
  const size = 200 / count;
  for (let row = 0; row < count; row++) {
    let start = 0;
    for (let column = 1; column <= count; column++) {
      const colour = squares[row * count + start];
      if (column < count && squares[row * count + column] === colour) continue;
      const width = (column - start) * size;
      const run = `M${start * size} ${row * size}h${width}v${size}h${-width}z`;
      paths.set(colour, (paths.get(colour) ?? '') + run);
      start = column;
    }
  }
  return [...paths].map(([fill, path]): PictureShape => ({ path, fill, sharpEdges: true }));
};

/** The palette colour of each pixel, so that smoothed edges add no colours. */
function nearestColours(pixels: Uint8ClampedArray, palette: readonly string[]): string[] {
  const candidates = palette.map((colour) => ({ colour, rgb: hexToRgb(colour) }));
  const nearest: string[] = [];
  for (let at = 0; at < pixels.length; at += 3) {
    let best = Infinity;
    let match = palette[0];
    for (const { colour, rgb } of candidates) {
      const distance =
        (rgb[0] - pixels[at]) ** 2 +
        (rgb[1] - pixels[at + 1]) ** 2 +
        (rgb[2] - pixels[at + 2]) ** 2;
      if (distance < best) {
        best = distance;
        match = colour;
      }
    }
    nearest.push(match);
  }
  return nearest;
}

export const PIXEL: DrawingStyle = {
  name: 'Pixel',
  description: 'Small squares, like in an old game.',
  draw,
  canBeHandDrawn: false,
};

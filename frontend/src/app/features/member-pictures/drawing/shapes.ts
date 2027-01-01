import { circle } from './geometry';
import type { PictureShape } from '../models/member-picture.model';

export const LEAF_GREEN = '#3f8f5f';
export const DARK_LEAF_GREEN = '#2b6b45';

export const fill = (path: string, colour: string, opacity?: number): PictureShape => ({
  path,
  fill: colour,
  opacity,
});

export const line = (
  path: string,
  colour: string,
  width: number,
  opacity?: number,
): PictureShape => ({ path, stroke: colour, strokeWidth: width, opacity });

/** A dark eye with a small highlight. */
export const eye = (x: number, y: number, radius = 6): PictureShape[] => [
  fill(circle(x, y, radius), '#1f2230'),
  fill(circle(x + radius * 0.3, y - radius * 0.35, radius * 0.34), '#ffffff'),
];

export function shapeToSvg(shape: PictureShape): string {
  const { path, fill, stroke, strokeWidth, opacity, flatEnds, sharpEdges } = shape;
  const ends = flatEnds ? '' : ' stroke-linecap="round" stroke-linejoin="round"';
  const outline = stroke ? ` stroke="${stroke}" stroke-width="${strokeWidth}"${ends}` : '';
  const transparency = opacity ? ` opacity="${opacity}"` : '';
  const edges = sharpEdges ? ' shape-rendering="crispEdges"' : '';
  return `<path d="${path}" fill="${fill ?? 'none'}"${outline}${transparency}${edges}/>`;
}

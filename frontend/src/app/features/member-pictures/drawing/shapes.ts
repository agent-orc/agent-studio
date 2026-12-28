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

export function shapeToSvg({ path, fill, stroke, strokeWidth, opacity }: PictureShape): string {
  const outline = stroke
    ? ` stroke="${stroke}" stroke-width="${strokeWidth}" stroke-linecap="round" stroke-linejoin="round"`
    : '';
  const transparency = opacity ? ` opacity="${opacity}"` : '';
  return `<path d="${path}" fill="${fill ?? 'none'}"${outline}${transparency}/>`;
}

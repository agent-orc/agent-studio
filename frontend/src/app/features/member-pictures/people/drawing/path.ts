import { round } from '../../drawing/geometry';

/**
 * Paths of people hold only pairs of numbers after `M`, `L`, `C`, `Q` and `Z`, so that a style can
 * move their points. The only exceptions are the backgrounds, dots and squares of single styles.
 */
export function mapPoints(
  path: string,
  move: (x: number, y: number) => readonly [x: number, y: number],
): string {
  return path.replace(/(-?\d*\.?\d+)[ ,](-?\d*\.?\d+)/g, (_, x: string, y: string) =>
    move(+x, +y).map(round).join(' '),
  );
}

/** The path mirrored at the vertical middle line. */
export const mirrored = (path: string): string => mapPoints(path, (x, y) => [200 - x, y]);

/** The path together with its mirror image. */
export const onBothSides = (path: string): string => path + mirrored(path);

/** A rectangle with movable points, with rounded corners when a radius is given. */
export function block(x: number, y: number, width: number, height: number, radius = 0): string {
  const r = Math.min(radius, width / 2, height / 2);
  const right = x + width;
  const bottom = y + height;
  if (!r) return `M${x} ${y}L${right} ${y}L${right} ${bottom}L${x} ${bottom}Z`;
  return (
    `M${x + r} ${y}L${right - r} ${y}Q${right} ${y} ${right} ${y + r}` +
    `L${right} ${bottom - r}Q${right} ${bottom} ${right - r} ${bottom}` +
    `L${x + r} ${bottom}Q${x} ${bottom} ${x} ${bottom - r}` +
    `L${x} ${y + r}Q${x} ${y} ${x + r} ${y}Z`
  );
}

/** The whole drawing area. */
export const FULL_AREA = block(0, 0, 200, 200);

/** Shortens the numbers of a path to one decimal place. */
export const shortNumbers = (path: string): string =>
  path.replace(/-?\d*\.\d\d+(?:e-\d+)?/g, (value) => String(round(+value)));

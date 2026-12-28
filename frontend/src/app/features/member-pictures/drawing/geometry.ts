/** Path builders for the 200 by 200 drawing area. Angles are in degrees. */

type Point = readonly [x: number, y: number];

export const round = (value: number): number => Math.round(value * 10) / 10;

const radians = (degrees: number): number => (degrees * Math.PI) / 180;

export function ellipse(x: number, y: number, rx: number, ry: number, angle = 0): string {
  const cos = Math.cos(radians(angle));
  const sin = Math.sin(radians(angle));
  const k = 0.5523;
  const p = (a: number, b: number) =>
    `${round(x + a * cos - b * sin)} ${round(y + a * sin + b * cos)}`;
  return (
    `M${p(-rx, 0)}` +
    `C${p(-rx, -ry * k)} ${p(-rx * k, -ry)} ${p(0, -ry)}` +
    `C${p(rx * k, -ry)} ${p(rx, -ry * k)} ${p(rx, 0)}` +
    `C${p(rx, ry * k)} ${p(rx * k, ry)} ${p(0, ry)}` +
    `C${p(-rx * k, ry)} ${p(-rx, ry * k)} ${p(-rx, 0)}Z`
  );
}

export const circle = (x: number, y: number, radius: number): string =>
  ellipse(x, y, radius, radius);

export const polygon = (points: readonly Point[]): string =>
  `M${points.map((point) => point.map(round).join(' ')).join('L')}Z`;

/** A rectangle, with rounded corners when a radius is given. */
export function box(x: number, y: number, width: number, height: number, radius = 0): string {
  if (!radius) return `M${x} ${y}h${width}v${height}h${-width}z`;
  const right = x + width;
  const bottom = y + height;
  return (
    `M${x + radius} ${y}H${right - radius}Q${right} ${y} ${right} ${y + radius}` +
    `V${bottom - radius}Q${right} ${bottom} ${right - radius} ${bottom}` +
    `H${x + radius}Q${x} ${bottom} ${x} ${bottom - radius}` +
    `V${y + radius}Q${x} ${y} ${x + radius} ${y}Z`
  );
}

/** A petal around the centre (x, y), from the inner to the outer radius. */
export function petal(
  x: number,
  y: number,
  inner: number,
  outer: number,
  width: number,
  angle: number,
  pointed: 0 | 1 = 1,
): string {
  const cos = Math.cos(radians(angle));
  const sin = Math.sin(radians(angle));
  const p = (along: number, across: number) =>
    `${round(x + along * cos - across * sin)} ${round(y + along * sin + across * cos)}`;
  const middle = inner + (outer - inner) * (pointed ? 0.5 : 0.72);
  const shoulder = middle + (pointed ? 6 : outer - middle);
  return (
    `M${p(inner, 0)}C${p(inner + 4, -width)} ${p(shoulder, -width)} ${p(outer, 0)}` +
    `C${p(shoulder, width)} ${p(inner + 4, width)} ${p(inner, 0)}Z`
  );
}

/**
 * Adds the mirror image of a path, across the vertical centre line of the drawing area.
 * The path may only hold absolute commands that take pairs of x and y.
 */
export const mirrored = (path: string): string =>
  path +
  path.replace(
    /(-?[\d.]+) (-?[\d.]+)/g,
    (_, x: string, y: string) => `${round(200 - Number(x))} ${y}`,
  );

/** Joins the paths of `count` shapes spread evenly around a circle. */
export const ring = (
  count: number,
  path: (angle: number, index: number) => string,
  start = 0,
): string => Array.from({ length: count }, (_, i) => path(start + (i * 360) / count, i)).join('');

/** Joins the paths of a grid of `count` by `count` cells that covers the drawing area. */
export function grid(
  count: number,
  path: (x: number, y: number, size: number, column: number, row: number) => string,
): string {
  const size = 200 / count;
  let paths = '';
  for (let row = 0; row < count; row++) {
    for (let column = 0; column < count; column++) {
      paths += path(column * size, row * size, size, column, row);
    }
  }
  return paths;
}

/** A repeatable random sequence, so a picture always looks the same. */
export const seededRandom = (seed: number): (() => number) => mulberry32(seed * 7919 + 13);

/** A repeatable random sequence that starts from a text. */
export function randomFromText(seed: string): () => number {
  let hash = 2166136261;
  for (const character of seed) hash = Math.imul(hash ^ character.charCodeAt(0), 16777619);
  return mulberry32(hash);
}

function mulberry32(start: number): () => number {
  let state = start;
  return () => {
    state = (state + 0x6d2b79f5) | 0;
    let t = Math.imul(state ^ (state >>> 15), 1 | state);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

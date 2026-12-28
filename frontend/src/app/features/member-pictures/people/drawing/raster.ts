import type { PictureShape } from '../../models/member-picture.model';
import { hexToRgb } from './oklab';

/**
 * Turns shapes into a small square of pixels. Some styles read the colours of their squares, dots
 * and triangles from it. A canvas of the browser would smooth edges differently on each machine
 * and so change the text of a picture, therefore this file fills the shapes itself.
 */

type Point = readonly [x: number, y: number];
interface Outline {
  readonly points: readonly Point[];
  readonly closed: boolean;
}
interface Edge {
  readonly top: number;
  readonly bottom: number;
  readonly x: number;
  readonly slope: number;
  readonly winding: 1 | -1;
}

const CURVE_STEPS = 12;
const JOINT_STEPS = 12;
const LINES_PER_PIXEL = 8;

/** Returns the red, green and blue values of size by size pixels, row by row, on white. */
export function rasterise(shapes: readonly PictureShape[], size: number): Uint8ClampedArray {
  const pixels = new Float32Array(size * size * 3).fill(255);
  for (const { path, fill, stroke, strokeWidth = 1, opacity } of shapes) {
    const outlines = readPath(path, size / 200);
    if (fill) {
      paint(
        pixels,
        size,
        outlines.map(({ points }) => points),
        fill,
        opacity || 1,
      );
    }
    if (stroke) {
      const radius = (strokeWidth * size) / 400;
      paint(
        pixels,
        size,
        outlines.flatMap((o) => strokeAreas(o, radius)),
        stroke,
        opacity || 1,
      );
    }
  }
  return Uint8ClampedArray.from(pixels);
}

/** Reads the path commands that the drawings use and turns curves into short lines. */
function readPath(path: string, scale: number): Outline[] {
  const outlines: { points: Point[]; closed: boolean }[] = [];
  let points: Point[] = [];
  let x = 0;
  let y = 0;
  /** The last control point of the curve before. */
  let handle: Point = [0, 0];
  const add = (toX: number, toY: number) => {
    x = toX;
    y = toY;
    points.push([x * scale, y * scale]);
  };
  for (const [, command, text] of path.matchAll(/([A-Za-z])([^A-Za-z]*)/g)) {
    const n = (text.match(/-?\d*\.?\d+/g) ?? []).map(Number);
    switch (command) {
      case 'M':
        points = [];
        outlines.push({ points, closed: false });
        add(n[0], n[1]);
        break;
      case 'L':
        add(n[0], n[1]);
        break;
      case 'H':
        add(n[0], y);
        break;
      case 'V':
        add(x, n[0]);
        break;
      case 'h':
        add(x + n[0], y);
        break;
      case 'v':
        add(x, y + n[0]);
        break;
      case 'Q':
      case 'C':
      case 'S':
      case 'T': {
        const start: Point = [x, y];
        // A smooth curve starts in the direction in which the curve before it ended.
        if (command === 'S' || command === 'T') n.unshift(2 * x - handle[0], 2 * y - handle[1]);
        handle = [n[n.length - 4], n[n.length - 3]];
        for (let step = 1; step <= CURVE_STEPS; step++) {
          add(
            curveAt(step / CURVE_STEPS, [start[0], ...n.filter((_, i) => i % 2 === 0)]),
            curveAt(step / CURVE_STEPS, [start[1], ...n.filter((_, i) => i % 2 === 1)]),
          );
        }
        break;
      }
      case 'Z':
      case 'z':
        outlines[outlines.length - 1].closed = true;
        break;
      default:
        throw new Error(`Path command not supported: ${command}`);
    }
  }
  return outlines;
}

/** The value of a Bezier curve with these control values. */
function curveAt(t: number, values: readonly number[]): number {
  let level = values;
  while (level.length > 1) {
    level = level.slice(1).map((value, i) => level[i] + (value - level[i]) * t);
  }
  return level[0];
}

/** The areas of a line with round ends: a box for each part and a disc for each point. */
function strokeAreas({ points, closed }: Outline, radius: number): Point[][] {
  const areas = points.map(([x, y]) =>
    Array.from({ length: JOINT_STEPS }, (_, i): Point => {
      const angle = (i * 2 * Math.PI) / JOINT_STEPS;
      return [x + radius * Math.cos(angle), y + radius * Math.sin(angle)];
    }),
  );
  const path = closed ? [...points, points[0]] : points;
  for (let i = 1; i < path.length; i++) {
    const [x0, y0] = path[i - 1];
    const [x1, y1] = path[i];
    const length = Math.hypot(x1 - x0, y1 - y0);
    if (!length) continue;
    const dx = ((x1 - x0) * radius) / length;
    const dy = ((y1 - y0) * radius) / length;
    // The boxes turn the same way as the discs, so that overlaps stay filled.
    areas.push([
      [x0 + dy, y0 - dx],
      [x1 + dy, y1 - dx],
      [x1 - dy, y1 + dx],
      [x0 - dy, y0 + dx],
    ]);
  }
  return areas;
}

/** Fills the areas with the nonzero winding rule and blends the colour into the pixels. */
function paint(
  pixels: Float32Array,
  size: number,
  areas: readonly (readonly Point[])[],
  colour: string,
  opacity: number,
): void {
  const edges = areas.flatMap(edgesOf).sort((a, b) => a.top - b.top);
  if (!edges.length) return;
  const rgb = hexToRgb(colour);
  const coverage = new Float32Array(size);
  const bottom = edges.reduce((lowest, edge) => Math.max(lowest, edge.bottom), 0);
  const lastRow = Math.min(size, Math.ceil(bottom));
  let next = 0;
  let active: Edge[] = [];
  for (let row = Math.max(0, Math.floor(edges[0].top)); row < lastRow; row++) {
    coverage.fill(0);
    for (let i = 0; i < LINES_PER_PIXEL; i++) {
      const y = row + (i + 0.5) / LINES_PER_PIXEL;
      while (next < edges.length && edges[next].top <= y) active.push(edges[next++]);
      active = active.filter((edge) => edge.bottom > y);
      coverLine(coverage, active, y);
    }
    for (let column = 0; column < size; column++) {
      const share = Math.min(1, coverage[column] / LINES_PER_PIXEL) * opacity;
      if (!share) continue;
      const at = (row * size + column) * 3;
      for (let part = 0; part < 3; part++) {
        pixels[at + part] += (rgb[part] - pixels[at + part]) * share;
      }
    }
  }
}

function edgesOf(points: readonly Point[]): Edge[] {
  return points.flatMap(([x0, y0], i): Edge[] => {
    const [x1, y1] = points[(i + 1) % points.length];
    if (y0 === y1) return [];
    const slope = (x1 - x0) / (y1 - y0);
    return y0 < y1
      ? [{ top: y0, bottom: y1, x: x0, slope, winding: 1 }]
      : [{ top: y1, bottom: y0, x: x1, slope, winding: -1 }];
  });
}

/** Adds the covered part of each pixel on one horizontal line. */
function coverLine(coverage: Float32Array, active: readonly Edge[], y: number): void {
  const crossings = active
    .map(({ top, x, slope, winding }) => ({ x: x + (y - top) * slope, winding }))
    .sort((a, b) => a.x - b.x);
  let winding = 0;
  let start = 0;
  for (const crossing of crossings) {
    if (!winding) start = crossing.x;
    winding += crossing.winding;
    if (winding) continue;
    const from = Math.max(0, start);
    const to = Math.min(coverage.length, crossing.x);
    for (let column = Math.floor(from); column < to; column++) {
      coverage[column] += Math.min(to, column + 1) - Math.max(from, column);
    }
  }
}

/** The height of a line covers at least this part of its largest value, so that small changes look small. */
const SMALLEST_SPAN = 0.2;
const TOP = 4;
const BOTTOM = 96;

interface LinePoint {
  readonly index: number;
  /** Percent of the width and of the height, from the top left. */
  readonly x: number;
  readonly y: number;
}

interface LineShape {
  readonly points: readonly LinePoint[];
  /** Path data for a view box of 100 by 100. A week without a value leaves a gap. */
  readonly path: string;
  readonly goalY: number | null;
}

/** The line of a number over the weeks; null for fewer than two values. */
export function lineShape(series: readonly (number | null)[], target: number | null = null): LineShape | null {
  const values = series.filter(value => value !== null);
  if (values.length < 2) return null;
  const all = target === null ? values : [...values, target];
  const [low, high] = [Math.min(...all), Math.max(...all)];
  const span = Math.max(high - low, SMALLEST_SPAN * Math.max(Math.abs(high), Math.abs(low))) || 1;
  const floor = (high + low) / 2 - span / 2;
  const y = (value: number) => Math.round((BOTTOM - (BOTTOM - TOP) * (value - floor) / span) * 100) / 100;
  // Each point stands in the middle of its week, where the finger meets it.
  const x = (index: number) => Math.round((index + 0.5) / series.length * 10_000) / 100;
  const points = series.flatMap((value, index) => value === null ? [] : [{ index, x: x(index), y: y(value) }]);
  const path = points.map((point, at) => {
    const joined = points[at - 1]?.index === point.index - 1;
    // A single value between two gaps is a line without length; its round ends draw a dot.
    const alone = !joined && points[at + 1]?.index !== point.index + 1;
    return `${joined ? 'L' : 'M'}${point.x} ${point.y}${alone ? `L${point.x} ${point.y}` : ''}`;
  }).join('');
  return { points, path, goalY: target === null ? null : y(target) };
}

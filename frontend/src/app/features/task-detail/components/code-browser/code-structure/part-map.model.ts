import type { CardPart, CardPartLink } from '../../../../../models/card-structure.model';
import { textWidth } from '../../../tabs/delivery/delivery-chart/delivery-chart.model';
import { changeText, number, testedShare, testedText } from './part-facts';

/**
 * Places the parts of a change and the arrows between them (AGT-5862). All numbers are pixels.
 *
 * Parts stand in rows of two or three. Below each row lies a channel in which every arrow that does not
 * join neighbours has a stretch of its own height. Arrows leave a part at their own place on its edge.
 * A number stands in the gap between two columns, or on the line that joins two parts one above the other.
 * No other line runs there, so numbers never touch a line, a part or each other.
 */
const MOST_PARTS = 9;
const EDGE = 16;
const LEAST_BOX = 200;
const MOST_BOX = 340;
const LEAST_GAP = 104;
const BOX_HEIGHT = 92;
const INSET = 12;
const HEADING = 26;
const ROW_GAP = 24;
const LABEL_HEIGHT = 18;
const LEVEL = 22;
const CLEAR = 14;
const LANE = 10;
/** The most room that the arrows around the rows may take on one side, as a share of the width. */
const MOST_LANES = 0.12;
const CORNER = 12;
const HEAD = 7;
/** From the edge of a part to the number on a line down; the head of an arrow fits before it. */
const HEAD_ROOM = HEAD + 5;
/** Half the distance between two arrows that join the same neighbours. */
const PAIR = 13;
const NAME_SIZE = 14;
const LABEL_FONT = 12;

type Point = readonly [x: number, y: number];

interface PartBox {
  readonly part: CardPart;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  readonly name: string;
  readonly change: string;
  readonly tested: string;
  readonly share: number | null;
}

export interface PartArrow {
  readonly link: CardPartLink;
  readonly points: readonly Point[];
  readonly path: string;
  readonly head: string;
  /** The number and its place; x and y are its centre. */
  readonly label: { readonly text: string; readonly x: number; readonly y: number; readonly width: number; readonly height: number };
}

export interface PartMap {
  readonly width: number;
  readonly height: number;
  readonly areas: readonly { readonly label: string; readonly y: number }[];
  readonly boxes: readonly PartBox[];
  readonly arrows: readonly PartArrow[];
  /** The parts without a box of their own. */
  readonly more: { readonly x: number; readonly y: number; readonly width: number; readonly height: number; readonly parts: readonly CardPart[] } | null;
}

interface Cell { readonly part: CardPart; readonly row: number; readonly column: number }
type Course = 'side' | 'down' | 'channel' | 'around';
interface Route {
  readonly link: CardPartLink;
  /** The upper cell, or the left one of a row. */
  readonly start: Cell;
  readonly end: Cell;
  readonly reversed: boolean;
  readonly course: Course;
  /** The side of the map an arrow around a row takes. */
  readonly around: 1 | -1;
}
interface Stretch { readonly route: Route; readonly channel: number; readonly from: number; readonly to: number }

export const AREA_LABELS: Readonly<Record<CardPart['area'], string>> = { interface: 'Interface', server: 'Server' };

export function layoutPartMap(parts: readonly CardPart[], links: readonly CardPartLink[], width: number): PartMap {
  const shown = mostChanged(parts);
  const columns = width >= 2 * EDGE + 3 * LEAST_BOX + 2 * LEAST_GAP ? 3 : 2;
  const rows = (['interface', 'server'] as const).flatMap(area => chunks(shown.filter(part => part.area === area), columns));
  const cells = new Map(rows.flatMap((row, at) => row.map((part, column): [string, Cell] => [part.id, { part, row: at, column }])));
  const routes = links.flatMap(link => routeOf(link, cells, columns));

  const lanes = (side: 1 | -1): Route[] => routes.filter(route => route.course === 'around' && route.around === side);
  const lane = (side: 1 | -1): number => Math.min(LANE, MOST_LANES * width / lanes(side).length || LANE);
  const left = EDGE + lane(-1) * lanes(-1).length;
  const right = EDGE + lane(1) * lanes(1).length;
  const room = width - left - right;
  const box = Math.min(MOST_BOX, (room - LEAST_GAP * (columns - 1)) / columns);
  const gap = (room - box * columns) / (columns - 1);
  const columnX = (column: number): number => left + column * (box + gap);

  const widest = Math.max(0, ...routes.map(route => labelWidth(route.link)));
  const ports = placePorts(routes, widest + CORNER, column => ({ from: columnX(column), to: columnX(column) + box }));
  const laneX = new Map([...lanes(-1).map((route, at): [Route, number] => [route, left - lane(-1) * (at + 1)]),
    ...lanes(1).map((route, at): [Route, number] => [route, width - right + lane(1) * (at + 1)])]);
  const stretches = routes.flatMap((route): Stretch[] => {
    const [from, to] = [ports.get(portKey(route, 'start')) ?? 0, ports.get(portKey(route, 'end')) ?? 0];
    if (route.course === 'channel') return [{ route, channel: route.start.row, from, to }];
    if (route.course !== 'around') return [];
    const outside = laneX.get(route) ?? 0;
    return [{ route, channel: route.start.row, from, to: outside }, { route, channel: route.end.row - 1, from: outside, to }];
  });
  const levels = new Map(rows.flatMap((_, channel) => assignLevels(stretches.filter(stretch => stretch.channel === channel))));

  // The rows, from the top down; each channel is as high as its arrows need.
  const areas: { label: string; y: number }[] = [];
  const rowY: number[] = [];
  const levelTop: number[] = [];
  let y = EDGE;
  rows.forEach((row, at) => {
    const area = row[0].area;
    if (area !== rows[at - 1]?.[0].area) {
      areas.push({ label: AREA_LABELS[area], y: y + LABEL_FONT });
      y += HEADING;
    }
    rowY.push(y);
    y += BOX_HEIGHT;
    const down = routes.some(route => route.course === 'down' && route.start.row === at) ? HEAD_ROOM + LABEL_HEIGHT : 0;
    levelTop.push(y + down + CLEAR);
    const used = Math.max(0, ...stretches.filter(stretch => stretch.channel === at).map(stretch => (levels.get(stretch) ?? 0) + 1));
    y += used ? down + 2 * CLEAR + LEVEL * (used - 1) + CORNER : Math.max(ROW_GAP, down ? down + 2 * CLEAR : 0);
  });

  const levelY = (stretch: Stretch): number => levelTop[stretch.channel] + LEVEL * (levels.get(stretch) ?? 0);
  const gapCentre = (from: number, to: number): number => {
    const [low, high] = [Math.min(from, to), Math.max(from, to)];
    const before = Array.from({ length: columns - 1 }, (_, column) => columnX(column) + box)
      .find(edge => low <= edge && high >= edge + gap);
    return before === undefined ? NaN : before + gap / 2;
  };
  const arrows = routes.map(route => {
    const own = stretches.filter(stretch => stretch.route === route);
    const points: Point[] = [];
    let centre: Point;
    const both = links.some(link => link.from === route.link.to && link.to === route.link.from);
    const shift = both ? (route.reversed ? PAIR : -PAIR) : 0;
    const bottom = rowY[route.start.row] + BOX_HEIGHT;
    const target = route.end.row === route.start.row ? bottom : rowY[route.end.row];
    if (route.course === 'side') {
      const at = rowY[route.start.row] + BOX_HEIGHT / 2 + shift;
      points.push([columnX(route.start.column) + box, at], [columnX(route.end.column), at]);
      centre = [columnX(route.start.column) + box + gap / 2, at];
    } else if (route.course === 'down') {
      const x = columnX(route.start.column) + box / 2 + (both ? Math.sign(shift) * (widest / 2 + 3) : 0);
      points.push([x, bottom], [x, target]);
      centre = [x, bottom + HEAD_ROOM + LABEL_HEIGHT / 2];
    } else {
      points.push([own[0].from, bottom]);
      for (const stretch of own) points.push([stretch.from, levelY(stretch)], [stretch.to, levelY(stretch)]);
      points.push([own[own.length - 1].to, target]);
      const labelled = own.find(stretch => !Number.isNaN(gapCentre(stretch.from, stretch.to))) ?? own[0];
      centre = [gapCentre(labelled.from, labelled.to), levelY(labelled)];
    }
    if (route.reversed) points.reverse();
    return arrowOf(route.link, points, centre);
  });

  const hidden = parts.filter(part => !shown.includes(part));
  const more = hidden.length ? { x: left, y, width: box, height: 44, parts: hidden } : null;
  return {
    width, areas, arrows, more, height: more ? y + more.height + EDGE : y,
    boxes: [...cells.values()].map(({ part, row, column }) => ({
      part, x: columnX(column), y: rowY[row], width: box, height: BOX_HEIGHT,
      name: fit(part.name, box - 2 * INSET, NAME_SIZE), change: fit(changeText(part), box - 2 * INSET, LABEL_FONT),
      tested: testedText(part), share: testedShare(part),
    })),
  };
}

function mostChanged(parts: readonly CardPart[]): readonly CardPart[] {
  if (parts.length <= MOST_PARTS) return parts;
  const most = [...parts].sort((a, b) => b.added + b.removed - a.added - a.removed).slice(0, MOST_PARTS);
  return parts.filter(part => most.includes(part));
}

function chunks<T>(items: readonly T[], size: number): T[][] {
  return Array.from({ length: Math.ceil(items.length / size) }, (_, at) => items.slice(at * size, (at + 1) * size));
}

function routeOf(link: CardPartLink, cells: ReadonlyMap<string, Cell>, columns: number): Route[] {
  const [from, to] = [cells.get(link.from), cells.get(link.to)];
  if (!from || !to || from === to) return [];
  const reversed = from.row === to.row ? from.column > to.column : from.row > to.row;
  const [start, end] = reversed ? [to, from] : [from, to];
  const [down, across] = [end.row - start.row, Math.abs(end.column - start.column)];
  const course: Course = down === 0 ? (across === 1 ? 'side' : 'channel')
    : down > 1 ? 'around' : across === 0 ? 'down' : 'channel';
  // Around the side that leads over a gap, where the number finds its place.
  const around = start.column === columns - 1 && end.column === columns - 1 ? -1 : 1;
  return [{ link, start, end, reversed, course, around }];
}

const portKey = (route: Route, end: 'start' | 'end'): string => `${route.link.from}\n${route.link.to}\n${end}`;

/** One place per arrow on the edge of a part, left or right of the middle, which belongs to the straight arrows. */
function placePorts(routes: readonly Route[], middle: number, edges: (column: number) => { from: number; to: number }): Map<string, number> {
  const sides = new Map<string, { keys: string[]; column: number; direction: 1 | -1 }>();
  for (const route of routes) {
    if (route.course !== 'channel' && route.course !== 'around') continue;
    const ahead = route.end.column > route.start.column ? 1 : -1;
    const add = (end: 'start' | 'end', channel: number, column: number, direction: 1 | -1): void => {
      const side = `${channel} ${column} ${direction}`;
      const entry = sides.get(side) ?? { keys: [], column, direction };
      entry.keys.push(portKey(route, end));
      sides.set(side, entry);
    };
    add('start', route.start.row, route.start.column, route.course === 'around' ? route.around : ahead);
    add('end', route.course === 'around' ? route.end.row - 1 : route.start.row, route.end.column,
      route.course === 'around' ? route.around : ahead === 1 ? -1 : 1);
  }
  const places = new Map<string, number>();
  for (const { keys, column, direction } of sides.values()) {
    const { from, to } = edges(column);
    const centre = (from + to) / 2;
    const [low, high] = direction === 1 ? [centre + middle, to - INSET / 2] : [from + INSET / 2, centre - middle];
    keys.forEach((key, at) => places.set(key, low + (high - low) * (at + 0.5) / keys.length));
  }
  return places;
}

/** Stretches that do not meet share a height; short ones lie nearer to the parts. */
function assignLevels(stretches: readonly Stretch[]): [Stretch, number][] {
  const taken: { from: number; to: number }[][] = [];
  return [...stretches].sort((a, b) => Math.abs(a.to - a.from) - Math.abs(b.to - b.from)).map(stretch => {
    const [from, to] = [Math.min(stretch.from, stretch.to) - CORNER, Math.max(stretch.from, stretch.to) + CORNER];
    let level = taken.findIndex(spans => spans.every(span => to < span.from || from > span.to));
    if (level < 0) level = taken.push([]) - 1;
    taken[level].push({ from, to });
    return [stretch, level];
  });
}

const labelWidth = (link: CardPartLink): number => textWidth(number(link.uses)) + 8;

function arrowOf(link: CardPartLink, points: readonly Point[], centre: Point): PartArrow {
  const [tip, before] = [points[points.length - 1], points[points.length - 2]];
  const [dx, dy] = [Math.sign(tip[0] - before[0]), Math.sign(tip[1] - before[1])];
  const base: Point = [tip[0] - dx * HEAD, tip[1] - dy * HEAD];
  const half = HEAD / 2 + 1;
  return {
    link, points,
    path: roundedPath([...points.slice(0, -1), base]),
    head: `M${tip[0]} ${tip[1]}L${base[0] - dy * half} ${base[1] - dx * half}L${base[0] + dy * half} ${base[1] + dx * half}Z`,
    label: { text: number(link.uses), x: centre[0], y: centre[1], width: labelWidth(link), height: LABEL_HEIGHT },
  };
}

function roundedPath(points: readonly Point[]): string {
  const toward = (from: Point, to: Point, by: number): Point => {
    const length = Math.hypot(to[0] - from[0], to[1] - from[1]) || 1;
    return [from[0] + (to[0] - from[0]) * by / length, from[1] + (to[1] - from[1]) * by / length];
  };
  return points.map((point, at) => {
    if (at === 0) return `M${point[0]} ${point[1]}`;
    const [last, next] = [points[at - 1], points[at + 1]];
    if (!next) return `L${point[0]} ${point[1]}`;
    const radius = Math.min(CORNER, Math.hypot(point[0] - last[0], point[1] - last[1]) / 2, Math.hypot(next[0] - point[0], next[1] - point[1]) / 2);
    const [start, end] = [toward(point, last, radius), toward(point, next, radius)];
    return `L${start[0]} ${start[1]}Q${point[0]} ${point[1]} ${end[0]} ${end[1]}`;
  }).join('');
}

/** The text, cut with "…" when it could be wider than its box. The full text stands in the label of the part. */
function fit(text: string, width: number, size: number): string {
  const wide = (value: string): number => textWidth(value) * size / LABEL_FONT;
  if (wide(text) <= width) return text;
  let cut = text;
  while (cut && wide(`${cut}…`) > width) cut = cut.slice(0, -1);
  return `${cut.trimEnd()}…`;
}

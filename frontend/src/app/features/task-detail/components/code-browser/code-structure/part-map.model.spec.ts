import { describe, expect, it } from 'vitest';
import type { CardPart, CardPartLink } from '../../../../../models/card-structure.model';
import { layoutPartMap, type PartArrow, type PartMap } from './part-map.model';

const part = (area: CardPart['area'], at: number): CardPart => ({
  id: `${area}/${at}`, name: `Part ${at} with a long name`, area, files: 114, added: 12620 - at, removed: 2025, coveredLines: 84, lines: 100,
});
const parts = (interfaces: number, servers: number): CardPart[] => [
  ...Array.from({ length: interfaces }, (_, at) => part('interface', at)), ...Array.from({ length: servers }, (_, at) => part('server', at)),
];
/** Every part uses every other one of its area. */
const all = (list: readonly CardPart[]): CardPartLink[] => list.flatMap((from, a) => list.flatMap((to, b) =>
  from === to || from.area !== to.area ? [] : [{ from: from.id, to: to.id, uses: 1000 + 10 * a + b }]));

interface Box { left: number; right: number; top: number; bottom: number }
const touches = (a: Box, b: Box): boolean => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;
const label = ({ label: { x, y, width, height } }: PartArrow): Box => ({ left: x - width / 2, right: x + width / 2, top: y - height / 2, bottom: y + height / 2 });
const lines = ({ points }: PartArrow): Box[] => points.slice(1).map((to, at) => ({
  left: Math.min(points[at][0], to[0]) - 0.5, right: Math.max(points[at][0], to[0]) + 0.5,
  top: Math.min(points[at][1], to[1]) - 0.5, bottom: Math.max(points[at][1], to[1]) + 0.5,
}));
const boxes = (map: PartMap): Box[] => map.boxes.map(({ x, y, width, height }) => ({ left: x + 1, right: x + width - 1, top: y + 1, bottom: y + height - 1 }));

describe('layoutPartMap', () => {
  it.each([[1, 0], [2, 1], [3, 3], [4, 2], [0, 6], [0, 9], [5, 7]].flatMap(([a, b]) => [600, 760, 1040, 1380].map(width => [a, b, width])))(
    'keeps numbers, lines and parts apart for %i and %i parts at %i px', (interfaces, servers, width) => {
      const list = parts(interfaces, servers);
      const map = layoutPartMap(list, all(list), width);
      const drawn = new Set(map.boxes.map(box => box.part.id));
      expect(map.arrows).toHaveLength(all(list).filter(link => drawn.has(link.from) && drawn.has(link.to)).length);

      const faults: string[] = [];
      map.arrows.forEach((arrow, at) => {
        const own = label(arrow);
        const name = `${arrow.link.from} to ${arrow.link.to}`;
        if (!(own.left >= 0 && own.right <= width && own.top >= 0 && own.bottom <= map.height)) faults.push(`${name}: number outside`);
        const [tipX, tipY] = arrow.points[arrow.points.length - 1];
        if (touches(own, { left: tipX - 7, right: tipX + 7, top: tipY - 7, bottom: tipY + 7 })) faults.push(`${name}: number over the head`);
        for (const line of lines(arrow)) {
          if (line.left < 0 || line.right > width || line.bottom > map.height) faults.push(`${name}: line outside`);
          if (boxes(map).some(box => touches(line, box))) faults.push(`${name}: line over a part`);
        }
        if (boxes(map).some(box => touches(own, box))) faults.push(`${name}: number over a part`);
        map.arrows.forEach((other, index) => {
          if (index === at) return;
          if (touches(own, label(other))) faults.push(`${name}: number over a number`);
          if (lines(other).some(line => touches(own, line))) faults.push(`${name}: line of ${other.link.from} to ${other.link.to} through the number`);
        });
      });
      expect(faults).toEqual([]);
    });

  it('starts and ends each arrow at its parts and points at the used one', () => {
    const list = parts(0, 9);
    const map = layoutPartMap(list, all(list), 1380);
    const onEdge = (id: string, [x, y]: readonly [number, number]): boolean => {
      const box = map.boxes.find(entry => entry.part.id === id)!;
      const [right, bottom] = [box.x + box.width, box.y + box.height];
      return ((x === box.x || x === right) && y > box.y && y < bottom) || ((y === box.y || y === bottom) && x > box.x && x < right);
    };
    for (const { link, points, head } of map.arrows) {
      expect(onEdge(link.from, points[0])).toBe(true);
      expect(onEdge(link.to, points[points.length - 1])).toBe(true);
      expect(head.startsWith(`M${points[points.length - 1].join(' ')}L`)).toBe(true);
    }
  });

  it('joins neighbours with straight arrows side by side, and others with a curve below the row', () => {
    const list = parts(3, 0);
    const map = layoutPartMap(list, all(list), 1040);
    const arrow = (from: number, to: number): PartArrow => map.arrows.find(({ link }) => link.from === list[from].id && link.to === list[to].id)!;
    expect(arrow(0, 1).points).toHaveLength(2);
    expect(arrow(1, 0).points[0][1]).not.toBe(arrow(0, 1).points[0][1]);
    expect(arrow(0, 2).path).toContain('Q');
    expect(arrow(0, 2).label.y).toBeGreaterThan(map.boxes[0].y + map.boxes[0].height);
  });

  it('draws the nine parts with the most changed lines and counts the rest', () => {
    const list = parts(6, 6).map((entry, at) => ({ ...entry, added: at, removed: 0 }));
    const map = layoutPartMap(list, [], 1040);
    expect(map.boxes.map(box => box.part)).toEqual(list.slice(3));
    expect(map.more?.parts).toEqual(list.slice(0, 3));
    expect(map.areas.map(area => area.label)).toEqual(['Interface', 'Server']);
  });
});

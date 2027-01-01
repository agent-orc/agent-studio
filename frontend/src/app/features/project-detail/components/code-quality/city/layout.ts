import type { SourceFile } from '../quality-data';
import { district } from './questions';

export interface Rect {
  x: number;
  z: number;
  w: number;
  d: number;
}
interface Item {
  weight: number;
}
interface District extends Rect {
  key: string;
  weight: number;
  indices: number[];
}
export interface Lot extends Rect {
  area: number;
}
export interface Layout {
  blocks: Rect[];
  districts: District[];
  lots: Lot[];
}
const sum = (items: Item[]) => items.reduce((s, item) => s + item.weight, 0);
function inset(rect: Rect, p: number) {
  return { x: rect.x + p, z: rect.z + p, w: rect.w - 2 * p, d: rect.d - 2 * p };
}
// Greedily grow the next strip while its worst aspect ratio improves.
function squarify<T extends Item>(
  items: T[],
  { x, z, w, d }: Rect,
  place: (item: T, rect: Rect) => void,
) {
  const scale = (w * d) / sum(items);
  items.sort((a, b) => b.weight - a.weight);
  let i = 0;
  while (i < items.length) {
    const start = i,
      side = Math.min(w, d);
    let area = 0,
      worst = Infinity;
    while (i < items.length) {
      const size = items[i].weight * scale,
        next = area + size;
      const ratio = Math.max(
        (side * side * items[start].weight * scale) / (next * next),
        (next * next) / (side * side * size),
      );
      if (ratio > worst) break;
      area = next;
      worst = ratio;
      i++;
    }
    const thickness = area / side;
    let p = 0;
    for (let j = start; j < i; j++) {
      const length = (items[j].weight * scale) / thickness;
      place(
        items[j],
        w >= d
          ? { x, z: z + p, w: thickness, d: length }
          : { x: x + p, z, w: length, d: thickness },
      );
      p += length;
    }
    if (w >= d) {
      x += thickness;
      w -= thickness;
    } else {
      z += thickness;
      d -= thickness;
    }
  }
}

export function layout(files: SourceFile[]): Layout {
  const parts = new Map<string, Map<string, number[]>>();
  files.forEach((f, i) => {
    const features = parts.get(f.part) ?? new Map<string, number[]>();
    const key = district(f);
    const indices = features.get(key) ?? [];
    indices.push(i);
    features.set(key, indices);
    parts.set(f.part, features);
  });
  const groups = [...parts.values()].map((features) => {
    const zones = [...features].map(([key, indices]) => {
      const buildings = indices.map((index) => ({
        index,
        weight: Math.max(6, files[index].lines),
      }));
      return { key, indices, buildings, weight: sum(buildings) };
    });
    return { zones, weight: sum(zones) };
  });
  const blocks: Rect[] = [],
    districts: District[] = [],
    lots: Lot[] = [];
  squarify(groups, { x: -60, z: -120 / 2.9, w: 120, d: 120 / 1.45 }, (part, block) => {
    blocks.push(inset(block, Math.min(0.25, block.w * 0.1, block.d * 0.1)));
    const pad = groups.length > 1 ? Math.min(1, block.w * 0.1, block.d * 0.1) : 0;
    squarify(part.zones, inset(block, pad), (zone, bounds) => {
      const area = inset(bounds, Math.min(0.42, bounds.w * 0.08, bounds.d * 0.08));
      districts.push({ ...area, key: zone.key, indices: zone.indices, weight: zone.weight });
      squarify(
        zone.buildings,
        inset(area, Math.min(0.3, area.w * 0.05, area.d * 0.05)),
        (building, lot) => {
          const gap = Math.min(0.13, lot.w * 0.12, lot.d * 0.12);
          lots[building.index] = {
            x: lot.x + lot.w / 2,
            z: lot.z + lot.d / 2,
            w: Math.max(0.02, lot.w - 2 * gap),
            d: Math.max(0.02, lot.d - 2 * gap),
            area: lot.w * lot.d,
          };
        },
      );
    });
  });
  return { blocks, districts, lots };
}

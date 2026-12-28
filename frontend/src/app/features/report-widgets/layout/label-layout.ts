/** Places the texts of a chart so that no two of them overlap. All numbers are pixels. */
export interface Box { readonly left: number; readonly right: number; readonly top: number; readonly bottom: number }

export interface AxisLabel { readonly index: number; readonly text: string; readonly x: number }

/** Most labels on the horizontal axis. */
const AXIS_MAX = 7;
const AXIS_GAP = 4;
/** Average advance of the interface font per pixel of font size, on the wide side. */
const ADVANCE = 0.62;

export function textWidth(text: string, fontSize = 12): number {
  return Math.ceil(text.length * fontSize * ADVANCE);
}

export function clamp(value: number, low: number, high: number): number {
  return Math.max(low, Math.min(high, value));
}

function overlaps(one: Box, other: Box): boolean {
  return one.left < other.right && other.left < one.right && one.top < other.bottom && other.top < one.bottom;
}

export function firstFree<T extends { readonly box: Box }>(candidates: readonly T[], taken: readonly Box[]): T | null {
  return candidates.find(candidate => taken.every(box => !overlaps(candidate.box, box))) ?? null;
}

/** The last label and every n-th before it, with the smallest n that leaves them apart. */
export function axisLabels(texts: readonly string[], centres: readonly number[], width: number, showAll = false): readonly AxisLabel[] {
  const count = texts.length;
  for (let step = showAll ? 1 : Math.max(1, Math.ceil(count / AXIS_MAX)); step <= count; step++) {
    const labels = texts.flatMap((text, index) => {
      if ((count - 1 - index) % step) return [];
      const half = textWidth(text) / 2;
      return [{ index, text, x: half * 2 > width ? width / 2 : clamp(centres[index], half, width - half), half }];
    });
    if (labels.every((label, index) => !index || label.x - label.half >= labels[index - 1].x + labels[index - 1].half + AXIS_GAP)) {
      return labels.map(({ index, text, x }) => ({ index, text, x }));
    }
  }
  return [];
}

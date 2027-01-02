/**
 * Heights of a long list whose rows can wrap. A row starts with an estimate
 * and takes its measured height once it was on screen.
 */
export class LineWindow {
  private readonly heights: Float64Array;
  /** `tops[i]` is the top of row `i`; the last entry is the full height. */
  private readonly tops: Float64Array;

  constructor(readonly count: number, estimate: (index: number) => number) {
    this.heights = Float64Array.from({ length: count }, (_, index) => estimate(index));
    this.tops = new Float64Array(count + 1);
    this.sum(0);
  }

  get height(): number { return this.tops[this.count]; }

  top(index: number): number { return this.tops[Math.max(0, Math.min(index, this.count))]; }

  /** The rows that cover a part of the list, with `extra` rows on both sides. */
  range(scrollTop: number, viewport: number, extra: number): { start: number; end: number } {
    return {
      start: Math.max(0, this.indexAt(scrollTop) - extra),
      end: Math.min(this.count, this.indexAt(scrollTop + viewport) + 1 + extra),
    };
  }

  /** The row at a height of the list. */
  indexAt(y: number): number {
    let low = 0;
    let high = Math.max(0, this.count - 1);
    while (low < high) {
      const middle = (low + high + 1) >> 1;
      if (this.tops[middle] <= y) low = middle;
      else high = middle - 1;
    }
    return low;
  }

  /** Take measured heights of the rows from `start`; false when none differs. */
  measure(start: number, measured: readonly number[]): boolean {
    let first = -1;
    measured.forEach((height, offset) => {
      const index = start + offset;
      if (height <= 0 || index >= this.count || Math.abs(this.heights[index] - height) < 0.5) return;
      this.heights[index] = height;
      if (first < 0) first = index;
    });
    if (first < 0) return false;
    this.sum(first);
    return true;
  }

  private sum(from: number): void {
    for (let index = from; index < this.count; index++) this.tops[index + 1] = this.tops[index] + this.heights[index];
  }
}

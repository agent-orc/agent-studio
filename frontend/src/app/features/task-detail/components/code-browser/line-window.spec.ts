import { describe, expect, it } from 'vitest';
import { LineWindow } from './line-window';

describe('LineWindow', () => {
  it('covers the visible part of 5,000 lines and the rows around it', () => {
    const window = new LineWindow(5000, () => 20);
    expect(window.height).toBe(100_000);
    expect(window.range(0, 600, 20)).toEqual({ start: 0, end: 51 });
    expect(window.range(50_000, 600, 20)).toEqual({ start: 2480, end: 2551 });
    expect(window.range(99_400, 600, 20)).toEqual({ start: 4950, end: 5000 });
  });

  it('moves the rows below a row that wraps, and ignores heights it already has', () => {
    const window = new LineWindow(4, () => 20);
    expect(window.measure(1, [60, 20])).toBe(true);
    expect([0, 1, 2, 3, 4].map(index => window.top(index))).toEqual([0, 20, 80, 100, 120]);
    expect(window.indexAt(79)).toBe(1);
    expect(window.measure(1, [60, 20])).toBe(false);
    expect(window.measure(0, [0])).toBe(false);
  });

  it('holds an empty list', () => {
    const window = new LineWindow(0, () => 20);
    expect(window.height).toBe(0);
    expect(window.range(0, 600, 20)).toEqual({ start: 0, end: 0 });
  });
});

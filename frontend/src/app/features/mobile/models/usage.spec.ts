import { describe, expect, it } from 'vitest';
import type { NowResponse } from '../pages/now/models/now.model';
import { forecastText, usageLabel, usageRows } from './usage';

const CLOCK = Date.parse('2026-12-27T09:00:00Z');
const DAY = 86_400_000;
const answer = (usedPercent: number, daysLeft: number | null) => ({
  at: new Date(CLOCK).toISOString(), timeZone: 'UTC',
  subscriptions: [{ provider: 'claude', usedPercent, resetsAt: daysLeft === null ? null : new Date(CLOCK + daysLeft * DAY).toISOString() }],
}) as unknown as NowResponse;
const row = (used: number, daysLeft: number | null) => usageRows(answer(used, daysLeft), CLOCK)[0];

describe('usage', () => {
  it('forecasts the end of the week at this pace', () => {
    expect(row(42, 3.5)).toMatchObject({ name: 'Claude', used: 42, over: 50, end: 84, high: false });
    expect(row(60, 3.5)).toMatchObject({ end: 120, high: true });
    expect(row(50, 3.5)).toMatchObject({ end: 100, high: false });
    expect(forecastText(row(60, 3.5))).toBe('50 percent of the week is over. At the end: 120 percent at this pace.');
  });

  it('gives no forecast in the first hours or without a reset time', () => {
    expect(row(3, 6.9)).toMatchObject({ over: 1, end: null, high: false });
    expect(forecastText(row(3, 6.9))).toContain('too early');
    expect(row(30, null)).toMatchObject({ over: null, end: null, reset: null });
  });

  it('leaves out a reading of a week that ended', () => {
    expect(usageRows(answer(42, -1), CLOCK)).toEqual([]);
    expect(usageRows(null, CLOCK)).toEqual([]);
  });

  it('tells a screen reader what the rings show', () => {
    expect(usageLabel([row(60, 3.5)])).toBe('Tokens this week: Claude 60 percent, above 100 percent at the end at this pace. Show details');
    expect(usageLabel([])).toBe('Tokens this week: Not measured. Show details');
  });
});

import { describe, expect, it } from 'vitest';
import { amountOfTime, dayText, deadlineText, inSentence, momentText, shortMoment, waitText } from './round-text';

const NOW = new Date(2026, 11, 28, 0, 30);
const HOUR = 3_600_000;

describe('round texts', () => {
  it('names a day by the calendar of this device, not by 24 hours', () => {
    expect(momentText(new Date(2026, 11, 28, 0, 5), NOW)).toBe('Today, 00:05');
    expect(momentText(new Date(2026, 11, 27, 23, 50), NOW)).toBe('Yesterday, 23:50');
    expect(momentText(new Date(2026, 11, 26, 23, 50), NOW)).toMatch(/^Saturday,? 26 December$/);
    expect(dayText(new Date(2025, 11, 26), NOW)).toMatch(/^Friday,? 26 December 2025$/);
    expect(inSentence('Yesterday, 23:50')).toBe('yesterday, 23:50');
    expect(inSentence('Saturday 26 December')).toBe('Saturday 26 December');
  });

  it('gives an amount of time in its largest useful unit', () => {
    expect([0, 59, 60, 426, 48 * 60, 90 * 60].map(minutes => amountOfTime(minutes * 60_000)).map(({ value, unit }) => `${value} ${unit}`))
      .toEqual(['0 min', '59 min', '1 h', '7.1 h', '2 days', '3.8 days']);
    expect([0.5, 1, 23, 24, 50].map(hours => waitText(hours * HOUR))).toEqual(['less than an hour', '1 hour', '23 hours', '1 day', '2 days']);
  });
});

describe('the times of the round', () => {
  const now = new Date(2026, 11, 28, 9, 0);

  it('names a near moment by its weekday', () => {
    expect(shortMoment(new Date(2026, 11, 28, 7, 24), now)).toBe('Today 07:24');
    expect(shortMoment(new Date(2027, 0, 1, 7, 0), now)).toBe('Friday 07:00');
    expect(shortMoment(new Date(2027, 0, 4, 7, 0), now)).toMatch(/^Monday,? 4 January 2027$/);
  });

  it('reads midnight UTC as the whole day', () => {
    expect(deadlineText('2026-12-28T00:00:00Z', now)).toBe('Answer today');
    expect(deadlineText('2026-12-29T00:00:00Z', now)).toBe('Answer by tomorrow');
    expect(deadlineText('2026-12-31T00:00:00Z', now)).toMatch(/^Answer by Thursday,? 31 December$/);
    expect(deadlineText('2026-12-26T00:00:00Z', now)).toMatch(/^Overdue since Saturday,? 26 December$/);
    expect(deadlineText(new Date(2026, 11, 28, 16, 30).toISOString(), now)).toBe('Answer by 16:30');
    expect(deadlineText(new Date(2026, 11, 28, 8, 30).toISOString(), now)).toBe('Overdue since 08:30');
  });
});

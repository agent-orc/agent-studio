import { describe, expect, it } from 'vitest';
import { age, duration, moment } from './moment';

const NOW = new Date('2026-12-27T09:00:00Z');
const BERLIN = 'Europe/Berlin';

describe('moment', () => {
  it('writes durations and ages in words', () => {
    expect([0, 1, 24, 119, 120, 60 * 49].map(duration))
      .toEqual(['less than a minute', '1 minute', '24 minutes', '119 minutes', '2 hours', '2 days']);
    expect([0, 59_999, 180_000].map(age)).toEqual(['just now', 'just now', '3 minutes ago']);
  });

  it('shows times in the zone of the workspace', () => {
    expect(moment('2026-12-26T23:30:00Z', NOW, BERLIN)).toBe('00:30');
    expect(moment('2026-12-26T23:30:00Z', NOW, 'UTC')).toBe('Saturday, 23:30');
    expect(moment('2027-01-20T12:00:00Z', NOW, BERLIN)).toBe('20 January, 13:00');
  });
});

import { describe, expect, it } from 'vitest';
import { stateLine } from './state-line';

const now = new Date(2026, 11, 27, 18, 5);
const page = { at: new Date(2026, 11, 27, 14, 20).getTime(), fromCopy: false, failed: false };

describe('stateLine', () => {
  it('names the time of the shown state only while it is old', () => {
    expect(stateLine(false, page, now)).toBeNull();
    expect(stateLine(true, page, now)).toBe('Offline. State from 14:20.');
    expect(stateLine(false, { ...page, fromCopy: true }, now)).toBe('State from 14:20. Updating.');
    expect(stateLine(false, { ...page, fromCopy: true, failed: true }, now)).toBe('Could not refresh. State from 14:20.');
  });

  it('adds the day to an earlier state and says only "Offline" without one', () => {
    const at = new Date(2026, 11, 26, 9, 5).getTime();
    expect(stateLine(true, { ...page, at }, now)).toBe('Offline. State from 26 December, 09:05.');
    expect(stateLine(true, { ...page, at: null }, now)).toBe('Offline.');
    expect(stateLine(true, null, now)).toBe('Offline.');
  });
});

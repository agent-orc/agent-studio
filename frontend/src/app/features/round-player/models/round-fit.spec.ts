import { describe, expect, it } from 'vitest';
import { clockText, fitRound, partRange, planSeconds, spokenTime, timeRange } from './round-fit';
import type { SpeechMember } from './round-speech';

const member = (id: string, seconds: number[], over: Partial<SpeechMember> = {}): SpeechMember => ({
  instanceId: id, roleId: id, voice: 'v', rate: 1, fixedParts: null,
  parts: seconds.map(length => ({ text: 'Text.', seconds: length, levels: [], url: '' })), ...over,
});
/** One part: 5 + 5 + 0.7 = 10.7 s. All parts: 20 + 1.05 + 20 + 1.05 + 0.7 = 42.8 s. */
const TWO = [member('a', [5, 5, 5, 5]), member('b', [5, 5, 5, 5])];

describe('fit the round to the time', () => {
  it('starts with one part each, also when even that is too long', () => {
    expect(fitRound(TWO, 1)).toEqual([1, 1]);
    expect(planSeconds(TWO, [1, 1])).toBeCloseTo(10.7);
  });

  it('gives everybody all parts when there is time', () => {
    expect(fitRound(TWO, 600)).toEqual([4, 4]);
    expect(planSeconds(TWO, [4, 4])).toBeCloseTo(42.8);
  });

  it('adds second parts in the order of the members before any third part', () => {
    expect(fitRound(TWO, 17)).toEqual([2, 1]);
    expect(fitRound(TWO, 22)).toEqual([2, 2]);
    expect(fitRound(TWO, 27)).toEqual([3, 2]);
  });

  it('may exceed the time by half a second and no more', () => {
    // With one more part the round has 16.05 s.
    expect(fitRound(TWO, 15.56)).toEqual([2, 1]);
    expect(fitRound(TWO, 15.54)).toEqual([1, 1]);
  });

  it('skips a part that is too long, and nobody gets a later part without the one before', () => {
    expect(fitRound([member('a', [5, 60, 1]), member('b', [5, 5])], 25)).toEqual([1, 2]);
  });

  it('keeps a fixed length, long or short', () => {
    expect(fitRound([member('a', [5, 5, 5, 5]), member('b', [5, 5, 5, 5], { fixedParts: 3 })], 1)).toEqual([1, 3]);
    expect(fitRound([member('a', [5, 5, 5, 5], { fixedParts: 1 }), TWO[1]], 600)).toEqual([1, 4]);
    expect(partRange(member('a', [5, 5], { fixedParts: 4 })), 'never more than there is').toEqual({ min: 2, max: 2 });
  });

  it('divides by the speed of the member, not the pauses', () => {
    const fast = [member('a', [13, 13], { rate: 1.3 }), member('b', [5])];
    expect(planSeconds(fast, [2, 1])).toBeCloseTo(10 + 0.35 + 10 + 0.7 + 5);
    expect(fitRound(fast, 26)).toEqual([2, 1]);
    expect(fitRound([{ ...fast[0], rate: 1 }, fast[1]], 26)).toEqual([1, 1]);
  });

  it('offers whole steps that reach both ends', () => {
    expect(timeRange(TWO)).toEqual({ min: 10, max: 45 });
    expect(fitRound(TWO, 10)).toEqual([1, 1]);
    expect(fitRound(TWO, 45)).toEqual([4, 4]);
  });

  it('writes a time', () => {
    expect(clockText(75.4)).toBe('1:15');
    expect(clockText(59.6)).toBe('1:00');
    expect(spokenTime(75)).toBe('1 minute 15 seconds');
    expect(spokenTime(120)).toBe('2 minutes');
  });
});

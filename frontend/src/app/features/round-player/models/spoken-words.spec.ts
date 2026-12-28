import { describe, expect, it } from 'vitest';
import { loudnessAt, spokenWords, wordAt } from './spoken-words';

/** Weights: 3, 4 + 2, 3, 4 + 4 make 20. */
const WORDS = spokenWords('Two new, bad bug.');

describe('mark the spoken word', () => {
  it('spreads the words by their characters and rests after a comma and a full stop', () => {
    expect(WORDS.map(word => word.text)).toEqual(['Two', 'new,', 'bad', 'bug.']);
    expect(WORDS.map(word => word.start * 20)).toEqual([0, 3, 9, 12].map(value => expect.closeTo(value)));
  });

  it('marks the first word at the start, the middle one in the middle and the last one at the end', () => {
    expect(wordAt(WORDS, 0)).toBe(0);
    expect(wordAt(WORDS, 0.14)).toBe(0);
    expect(wordAt(WORDS, 0.16)).toBe(1);
    expect(wordAt(WORDS, 0.44), 'the rest after the comma belongs to the word').toBe(1);
    expect(wordAt(WORDS, 0.5)).toBe(2);
    expect(wordAt(WORDS, 0.99)).toBe(3);
    expect(wordAt(WORDS, 1)).toBe(3);
  });

  it('sees the mark before a closing quote, and copes with an empty text', () => {
    const [first, second] = spokenWords('"Go." on');
    expect([first.start, second.start]).toEqual([0, expect.closeTo(9 / 11)]);
    expect(wordAt(spokenWords(' '), 0.5)).toBe(0);
  });

  it('reads the loudness at a place', () => {
    expect([0, 0.5, 1].map(place => loudnessAt([20, 60, 140], place))).toEqual([0.2, 0.6, 1]);
    expect(loudnessAt([], 0.5)).toBe(0);
  });
});

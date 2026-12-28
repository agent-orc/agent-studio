import { describe, expect, it } from 'vitest';
import recorded from '../../../../../../../testdata/presentation-style-text.json';
import { presentationStyleText } from './style-text';

describe('presentationStyleText', () => {
  it.each(recorded.cases)('$name', ({ tone, habit, text }) => {
    expect(presentationStyleText(tone, habit)).toBe(text);
    expect(text.length).toBeLessThanOrEqual(recorded.maxLength);
  });
});

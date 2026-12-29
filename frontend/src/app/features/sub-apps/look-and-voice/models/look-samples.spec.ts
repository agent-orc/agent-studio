import { describe, expect, it } from 'vitest';
import { failureText, missingText } from './look-samples';

describe('look samples', () => {
  it('names what each answer leaves out', () => {
    expect(missingText({ sameFacts: false, missingInCurrent: [], missingInDraft: ['3', 'red'] })).toBe('New tone leaves out: 3, red.');
    expect(missingText({ sameFacts: false, missingInCurrent: ['14:20'], missingInDraft: ['3'] })).toBe('As today leaves out: 14:20. New tone leaves out: 3.');
    expect(missingText({ sameFacts: true, missingInCurrent: [], missingInDraft: [] })).toBe('');
  });

  it('has a sentence for every failure, also for one of a later server', () => {
    expect(failureText('time-limit')).toBe('No answer within 60 seconds.');
    expect(failureText('later')).toBe('No answer. The model failed.');
    expect(failureText(null)).toBe('No answer. The model failed.');
  });
});

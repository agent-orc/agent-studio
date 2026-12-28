import { describe, expect, it } from 'vitest';
import type { DecideKind, DecideOption, DecideQuestion } from '../../../../decide';
import { OWN_ANSWER, actionText, answerOptions, answerText, asksWords, isComplete, newDraft, replyOf } from './decide-answer';

const yes: DecideOption = { id: 'yes', label: 'Yes', recommended: true };
const no: DecideOption = { id: 'no', label: 'No' };

function question(kind: DecideKind = 'card', patch: Partial<DecideQuestion> = {}): DecideQuestion {
  return { kind, options: [yes, no], ownAnswer: true, ...patch } as unknown as DecideQuestion;
}

describe('The entered answer', () => {
  it('offers the own answer last, and only where the server takes one', () => {
    expect(answerOptions(question()).map(option => option.id)).toEqual(['yes', 'no', OWN_ANSWER]);
    expect(answerOptions(question('approval', { ownAnswer: false }))).toHaveLength(2);
  });

  it('does not repeat the reason that stands above the options', () => {
    const known = <T>(value: T) => ({ state: 'known', value });
    const detail = { recommendation: known({ optionId: 'yes', reason: known('It is safe.') }) } as unknown as DecideQuestion['detail'];
    const text = (words: string) => answerOptions(question('delivery', { detail, options: [{ ...yes, text: words }] }))[0].text;
    expect(text('It is safe.')).toBeUndefined();
    expect(text('The work is done.')).toBe('The work is done.');
  });

  it('preselects only what is recommended and possible', () => {
    expect(newDraft(question()).selected).toEqual(['yes']);
    expect(newDraft(question('delivery', { options: [{ ...yes, disabled: true }] })).selected).toEqual([]);
    expect(newDraft(null)).toEqual({ selected: [], words: '', comment: null });
  });

  it('sends own words without an option and without the closed comment', () => {
    const draft = { selected: [OWN_ANSWER], words: '  Use both.  ', comment: 'old' };
    expect(asksWords(question(), draft)).toBe(true);
    expect(isComplete(question(), { ...draft, words: '   ' })).toBe(false);
    const reply = replyOf(question(), draft);
    expect(reply).toEqual({ optionIds: [], instruction: 'Use both.', ownAnswer: true });
    expect(actionText(question(), draft)).toBe('Send your answer');
    expect(answerText(question(), reply)).toBe('Use both.');
  });

  it('sends a comment beside an option, and none when it is empty', () => {
    const draft = { selected: ['yes'], words: 'left over', comment: ' Before Friday. ' };
    expect(replyOf(question(), draft)).toEqual({ optionIds: ['yes'], instruction: '', comment: 'Before Friday.' });
    expect(replyOf(question(), { ...draft, comment: ' ' })).toEqual({ optionIds: ['yes'], instruction: '' });
    expect(actionText(question(), draft)).toBe('Choose “Yes”');
    expect(actionText(question(), { ...draft, selected: ['yes', 'no'] })).toBe('Choose 2 answers');
    expect(actionText(question(), { ...draft, selected: [] })).toBe('Choose an answer');
  });

  it('asks for an instruction where the option needs one', () => {
    const stuck = question('stuck', { options: [], ownAnswer: false });
    const draft = { ...newDraft(stuck), words: 'Use the second disk.' };
    expect(isComplete(stuck, newDraft(stuck))).toBe(false);
    expect(isComplete(stuck, draft)).toBe(true);
    expect(actionText(stuck, draft)).toBe('Send instruction');
    expect(answerText(stuck, replyOf(stuck, draft))).toBe('Use the second disk.');
    const back = question('delivery', { ownAnswer: false, options: [{ id: 'send-back', label: 'Send back', asksInstruction: true }] });
    expect(answerText(back, { optionIds: ['send-back'], instruction: 'Use gigabytes.' })).toBe('Send back: Use gigabytes.');
  });
});

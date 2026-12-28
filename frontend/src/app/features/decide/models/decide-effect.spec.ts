import { describe, expect, it } from 'vitest';
import type { DecisionCardStarts, DocumentDecisionEntry } from '../../../models/project-docs.model';
import type { DecisionDetail } from '../../operator-attention';
import { decideEffect, readProgress, waitingCards } from './decide-effect';
import type { DecideKind, DecideQuestion, DecideReply } from './decide-question';

const waits = [{ key: 'A-1', title: 'The asking card' }, { key: 'A-2', title: 'Move the first server' }, { key: 'A-3', title: 'Done already', finished: true }, { key: 'A-4' }];

function question(kind: DecideKind): DecideQuestion {
  return { kind, item: { cardKey: 'A-1' }, options: [], detail: { decisionId: 'restore', whatWaits: { state: 'known', value: waits } } } as unknown as DecideQuestion;
}
const reply = (optionId: string): DecideReply => ({ optionIds: [optionId], instruction: '' });
const entry = (progress: unknown) => ({ progress }) as DocumentDecisionEntry;

describe('What an answer sets in motion', () => {
  it('lists the waiting cards by title, without the asking and the finished ones', () => {
    expect(waitingCards(question('card')).map(card => card.title)).toEqual(['Move the first server', 'A card without a title']);
    const effect = decideEffect(question('card'), reply('a'));
    expect(effect.cards.map(card => card.title)).toEqual(['Move the first server', 'A card without a title']);
    expect(effect.text).toBe('Your answer is saved. The team can go on with it.');
    expect(decideEffect(question('card'), { optionIds: [], instruction: 'x', ownAnswer: true }).text).toContain('from your words');
  });

  it('prefers the cards the settled question names', () => {
    const settled = { recordedChoice: { state: 'known', value: { affectedCards: [{ key: 'A-9', title: 'Build the third server' }] } } } as unknown as DecisionDetail;
    expect(decideEffect(question('card'), reply('a'), { settled }).cards).toEqual([{ key: 'A-9', title: 'Build the third server', state: null }]);
  });

  it('shows the start of the cards of a document answer', () => {
    const starts = { movesAllowed: true, message: null, answers: [
      { decisionId: 'other', title: '', optionIds: [], cards: [{ key: 'A-8', title: 'Other', status: 'started' }] },
      { decisionId: 'restore', title: '', optionIds: [], cards: [{ key: 'A-2', title: 'Move the first server', status: 'refused', reason: 'It has no plan yet.' }] },
    ] } as DecisionCardStarts;
    expect(decideEffect(question('dossier'), reply('a'), { starts }).cards)
      .toEqual([{ key: 'A-2', title: 'Move the first server', state: { tone: 'warning', label: 'Not moved. It has no plan yet.' } }]);
  });

  it('shows the step and the cards of the document when the server sends them', () => {
    const progress = { step: 'in-work', heldBy: 'A-2', cards: [{ key: 'A-2', title: 'Move the first server', lane: '3-ready' }] };
    const effect = decideEffect(question('dossier'), reply('a'), { entry: entry(progress) });
    expect(effect).toMatchObject({ step: { label: 'In work' }, heldBy: 'Move the first server', cards: [{ title: 'Move the first server' }] });
    expect(effect.cards[0].state?.label).not.toContain('3-');
    expect(readProgress(entry({ step: 'live', heldBy: { title: 'The release' } }))).toMatchObject({ step: { label: 'Live' }, heldBy: 'The release', cards: [] });
    expect(readProgress(entry({ step: 'decided', heldBy: 'B-7' }))?.heldBy, 'a key alone says nothing').toBeNull();
    for (const other of [undefined, null, 'live', { step: 'new-step' }]) expect(readProgress(entry(other))).toBeNull();
  });

  it('says in one sentence what happens for the other kinds', () => {
    const text = (kind: DecideKind, option: string) => decideEffect(question(kind), reply(option)).text;
    expect(text('delivery', 'accept')).toBe('The work is done. Its card is finished.');
    expect(text('delivery', 'send-back')).toBe('A new round starts with your instruction.');
    expect(text('approval', 'reject')).toBe('The step does not run.');
    expect(text('revert', 'keep')).toBe('Nothing changes.');
    expect(decideEffect(question('delivery'), reply('accept')).cards).toEqual([]);
  });
});

import { describe, expect, it } from 'vitest';
import type { DecideItem } from '../../../../decide';
import type { CardBrief } from './card-brief.model';
import { liveLine, morePictures, moreQuestions, progress, resultText, shownState, waitingItems } from './card-text';

const NOW = new Date('2026-12-27T09:00:00Z');
const card = (values: Partial<CardBrief> = {}): CardBrief => ({
  at: NOW.toISOString(), timeZone: 'UTC', key: 'AGT-1', title: 'Card', project: 'Studio', state: 'in-work', running: true, steps: [],
  waitsFor: [], pictures: [], pictureCount: 0, unavailable: [], ...values,
});
const item = (values: Partial<DecideItem> = {}): DecideItem => ({
  occurrenceId: 'o1', subjectKind: 'card', subjectKey: 'AGT-1', group: 'questions', title: 'Which?', shortText: 'Which one?',
  waitingSince: NOW.toISOString(), cardKey: 'AGT-1', ...values,
});

describe('card text', () => {
  it('finds what waits at this card, questions first, and never a document with a similar key', () => {
    const accept = item({ occurrenceId: 'o2', group: 'accept' });
    const found = waitingItems([accept, item({ cardKey: 'AGT-12' }), item({ subjectKind: 'dossier' }), item()], 'agt-1');
    expect(found.map(row => row.occurrenceId)).toEqual(['o1', 'o2']);
    expect(moreQuestions(found)).toBe('1 more point of this card waits on Decide.');
    expect(moreQuestions([item()])).toBeNull();
  });

  it('waits for the person while something is open, but a stuck or finished card stays what it is', () => {
    expect(shownState(card(), []).label).toBe('In work');
    expect(shownState(card(), [item()]).label).toBe('Waits for you');
    expect(shownState(card({ state: 'stuck' }), [item({ group: 'stuck' })]).label).toBe('Stuck');
    expect(shownState(card({ state: 'live' }), [item()]).label).toBe('Live');
  });

  it('marks a missing record of a finished card and keeps the next steps of an open one', () => {
    expect(progress(card({ state: 'finished', running: false }), NOW).map(step => step.text)).toEqual(Array(4).fill('Not measured'));
    expect(progress(card({ state: 'in-line', running: false }), NOW).map(step => step.text)).toEqual(Array(4).fill('Comes next'));
  });

  it('says why a result is missing, and nothing before there can be one', () => {
    expect(resultText(card({ result: 'It works.' }))).toBe('It works.');
    expect(resultText(card())).toBeNull();
    expect(resultText(card({ state: 'finished' }))).toBe('Nobody wrote down a result.');
    expect(resultText(card({ state: 'finished', unavailable: ['result'] }))).toBe('Not available right now.');
    expect(morePictures(card({ pictures: ['a'], pictureCount: 1 }))).toBeNull();
    expect(morePictures(card({ pictures: ['a'], pictureCount: 3 }))).toBe('And 2 more pictures in the full Studio.');
    expect(liveLine({ liveSince: '2026-12-27T08:00:00Z' }, NOW, 'UTC')).toBe('Live since today, 08:00');
    expect(liveLine({ liveSince: '2026-12-26T08:00:00Z' }, NOW, 'UTC')).toBe('Live since Saturday, 08:00');
  });
});

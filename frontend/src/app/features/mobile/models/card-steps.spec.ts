import { describe, expect, it } from 'vitest';
import { CARD_STEPS, stepViews, stepsBegun, type CardStep } from './card-steps';

const NOW = new Date('2026-12-27T09:00:00Z');
const BERLIN = 'Europe/Berlin';
const CODING: CardStep = { step: 'coding', startedAt: '2026-12-26T22:30:00Z', endedAt: '2026-12-27T08:54:00Z' };
const REVIEW: CardStep = { step: 'review', startedAt: '2026-12-27T08:54:00Z', endedAt: null };
const texts = (steps: readonly CardStep[], running: boolean, over: boolean) =>
  stepViews(CARD_STEPS, { steps, running, over }, NOW, BERLIN).map(step => step.text);

describe('card steps', () => {
  it('lists every step with its times', () => {
    expect(stepViews(CARD_STEPS.slice(0, 3), { steps: [CODING, REVIEW], running: true, over: false }, NOW, BERLIN)).toEqual([
      { name: 'Coding', text: 'Saturday, 23:30 to 09:54' },
      { name: 'Review', text: 'Runs since 09:54' },
      { name: 'Merge', text: 'Comes next' },
    ]);
  });

  it('does not say that a step runs when nobody works on it', () => {
    expect(texts([CODING, REVIEW], false, false)).toEqual(['Saturday, 23:30 to 09:54', 'Started at 09:54', 'Comes next', 'Comes next']);
  });

  it('says the day once and counts the steps that began', () => {
    expect(texts([{ ...CODING, endedAt: '2026-12-26T22:45:00Z' }], false, false)[0]).toBe('Saturday, 23:30 to 23:45');
    expect([[], [CODING], [CODING, REVIEW]].map(stepsBegun)).toEqual([0, 1, 2]);
  });

  it('says what nobody measured instead of leaving it out', () => {
    const finished: CardStep = { step: 'finished', startedAt: null, endedAt: '2026-12-26T12:00:00Z' };
    expect(texts([finished], false, true)).toEqual(['Not measured', 'Not measured', 'Not measured', 'Done on Saturday, 13:00']);
    expect(texts([CODING], false, true)).toEqual(['Saturday, 23:30 to 09:54', 'Not measured', 'Not measured', 'Not measured']);
    expect(texts([REVIEW], true, false)[0]).toBe('Not measured');
    expect(texts([], false, false)).toEqual(Array(4).fill('Comes next'));
  });
});

import { describe, expect, it } from 'vitest';
import { objectionNote, type RoundDay } from './round-day';
import type { RoundObjections } from './round-record';

const NOW = new Date('2026-12-28T12:00:00');

function day(objections?: RoundObjections, date = '2026-12-28'): RoundDay {
  return { date, members: [], ...(objections ? { objections } : {}) };
}

describe('objectionNote', () => {
  it('says that nobody objected, today only for the round of today', () => {
    expect(objectionNote(day({ state: 'none' }), NOW)).toBe('Nobody objected today.');
    expect(objectionNote(day({ state: 'none' }, '2026-12-25'), NOW)).toBe('Nobody objected in this round.');
  });

  it('never claims that nobody objected when the members were not asked or could not answer', () => {
    expect(objectionNote(day({ state: 'skipped', reason: 'round-time-over' }), NOW)).toBe('Nobody was asked for an objection. The round had to be ready.');
    expect(objectionNote(day({ state: 'failed', reason: 'no-host' }), NOW)).toBe('No objection, but not every member could answer. No host could take the session in time.');
  });

  it('is silent with an objection, before anybody was asked and without a round', () => {
    expect(objectionNote(day({ state: 'raised' }), NOW)).toBeNull();
    expect(objectionNote(day(), NOW)).toBeNull();
    expect(objectionNote(null, NOW)).toBeNull();
  });
});

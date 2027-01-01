import { describe, expect, it } from 'vitest';
import { changeLabel, countsByKind, mergeWalkLists, proposalState, walkState, walkTitle } from './design-walk';
import { FIXTURE_PREVIOUS_WALK, FIXTURE_WALK, fixtureDesignWalks } from '../testing/design-walk-fixtures';

describe('design walk model (AGT-5057)', () => {
  it('names the week and the Friday of a walk', () => {
    expect(walkTitle({ week: '2026-W50', date: '2026-12-11' })).toBe('Week 50 · 11 Dec 2026');
    expect(walkTitle({ week: '', date: '2026-12-04' })).toBe('4 Dec 2026');
  });

  it('sums findings by rule kind, soft before hard', () => {
    const [walk] = fixtureDesignWalks();
    expect(countsByKind(walk)).toEqual([{ kind: 'soft', label: 'Soft rules', count: 3 }]);
    expect(countsByKind({ rules: [
      { ruleId: 'DR-1', kind: 'hard', statement: null, count: 1, change: null },
      { ruleId: 'DR-13', kind: 'soft', statement: null, count: 2, change: null },
    ] }).map(kind => [kind.label, kind.count])).toEqual([['Soft rules', 2], ['Hard rules', 1]]);
  });

  it('labels changes and walk states', () => {
    expect([changeLabel(2), changeLabel(-1), changeLabel(0), changeLabel(null)]).toEqual(['+2', '−1', '±0', '']);
    expect(walkState({ findingCount: 0 })).toEqual({ label: 'No findings', tone: 'success' });
    expect(walkState({ findingCount: 1 })).toEqual({ label: '1 finding', tone: 'warning' });
  });

  it('tells where a proposed card stands without mapping the lane onto a tone', () => {
    expect(proposalState({ state: 'open', cardKey: null, lane: null }).label).toBe('Waits for the team lead');
    expect(proposalState({ state: 'rejected', cardKey: null, lane: null }).label).toBe('Declined');
    expect(proposalState({ state: 'accepted', cardKey: 'A-1', lane: '3-progress' })).toEqual({ label: 'Card open', tone: 'info' });
    expect(proposalState({ state: 'accepted', cardKey: 'A-1', lane: '5-human-review' })).toEqual({ label: 'Card open', tone: 'info' });
    expect(proposalState({ state: 'accepted', cardKey: 'A-1', lane: '6-completed' })).toEqual({ label: 'Card done', tone: 'success' });
    expect(proposalState({ state: 'accepted', cardKey: 'A-1', lane: null }).label).toBe('Card not on the board');
  });

  it('keeps each walk of a workspace once, newest first', () => {
    const walks = fixtureDesignWalks();
    const merged = mergeWalkLists([
      { project: 'B', walks: [walks[1]] },
      { project: 'A', walks },
    ]);
    expect(merged.map(walk => walk.id)).toEqual([FIXTURE_WALK, FIXTURE_PREVIOUS_WALK]);
  });
});

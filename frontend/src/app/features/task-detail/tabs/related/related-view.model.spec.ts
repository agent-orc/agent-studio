import { describe, expect, it } from 'vitest';
import type { CardConnection, CardConnections } from '../../../../models/card-connections.model';
import { connectionMap, hiddenNote, linkedBy, namedCards, noFilesReason, repairLabel } from './related-view.model';

const cards = (count: number, extra: Partial<CardConnection> = {}): CardConnection[] =>
  Array.from({ length: count }, (_, index) => ({ key: `AGT-${index + 1}`, title: 'A card', lane: '2-ready', ...extra }));

const connections = (over: Partial<CardConnections> = {}): CardConnections => ({
  integrationBranch: 'develop', neededFirst: [], buildsOn: [], repairs: [], others: [], subCards: [], hidden: 0,
  sameFiles: { rule: 'stops', cards: [], busyFiles: 0 }, ...over,
});

describe('related view model', () => {
  it.each([[0, 0, 0], [1, 1, 0], [4, 4, 0], [5, 4, 1], [12, 4, 8]])('shows of %i cards %i and a box for %i more', (count, shown, more) => {
    const { needed, builds } = connectionMap(connections({ neededFirst: cards(count), buildsOn: cards(count) }));
    for (const side of [needed, builds]) expect([side.cards.length, side.more]).toEqual([shown, more]);
  });

  it('counts the same cards as the table', () => {
    const data = connections({ sameFiles: { rule: 'stops', cards: cards(14, { files: 2 }), busyFiles: 0 } });
    expect(connectionMap(data).filesTitle).toBe('Changed the same files at the same time, 4 of 14');
  });

  it('is empty only without any connection', () => {
    expect(connectionMap(connections()).empty).toBe(true);
    expect(connectionMap(connections({ others: cards(1, { relation: 'related' }) })).empty).toBe(false);
  });

  it('lists the cards that name this one, but not those the card names itself', () => {
    const data = connections({ repairs: [{ key: 'AGT-9', broughtDelivery: true }],
      others: [{ key: 'AGT-1', relation: 'related' }, { key: 'AGT-2', relation: 'blocks' }, { key: 'AGT-3', relation: 'blockedBy' }] });
    expect(linkedBy(data, new Set(['AGT-1'])).map(card => `${card.key} ${card.word}`))
      .toEqual(['AGT-9 Brought it to develop', 'AGT-2 Blocked by this card']);
    expect(linkedBy(null, new Set())).toEqual([]);
  });

  it('lists a card that only its own raisedFollowUps links to this one', () => {
    // The read calls both directions "followUpOf"; only the references of this card tell them apart.
    const data = connections({ others: [{ key: 'AGT-4', title: 'Origin', relation: 'followUpOf' }] });
    expect(linkedBy(data, namedCards({ followUpOf: [] }))).toEqual([{ key: 'AGT-4', title: 'Origin', word: 'This card follows it' }]);
    expect(linkedBy(data, namedCards({ followUpOf: ['agt-4'] }))).toEqual([]);
  });

  it('says what a repair card did and how many cards are left out', () => {
    expect(repairLabel({ key: 'AGT-9', broughtDelivery: false }, 'develop')).toBe('Repairs the delivery');
    expect([0, 1, 2].map(hiddenNote)).toEqual([null, '1 card you may not read is left out', '2 cards you may not read are left out']);
  });

  it.each([
    [{ rule: 'time', gap: 'not-started' }, 'No agent has worked'],
    [{ rule: 'time', gap: 'no-files' }, 'No source file'],
    [{ rule: 'stops', gap: 'no-files' }, 'holds no files'],
    [{ rule: 'time', gap: 'no-merge-time' }, 'time of the merge'],
    [{ rule: 'time', busyFiles: 2 }, 'more than 40 cards'],
    [{ rule: 'stops' }, 'names no other card'],
    [{ rule: 'time' }, 'between the start and the merge'],
  ] as const)('explains an empty table: %o', (same, words) => {
    expect(noFilesReason(connections({ sameFiles: { cards: [], busyFiles: 0, ...same } }))).toContain(words);
  });
});

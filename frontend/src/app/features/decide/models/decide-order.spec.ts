import { describe, expect, it } from 'vitest';
import type { DecideItem } from './decide-item';
import { decideLead, decideOrder, dueOf, effortText, kindName, orderedItems, walkFrom } from './decide-order';

const NOW = new Date(2026, 11, 28, 9, 0).getTime();
const HOUR = 3_600_000;
const iso = (hours: number) => new Date(NOW + hours * HOUR).toISOString();

function item(id: string, patch: Partial<DecideItem> = {}): DecideItem {
  return { occurrenceId: `decision-card.opened|P|${id}`, subjectKind: 'card', subjectKey: id, group: 'questions', title: id, shortText: '',
    waitingSince: iso(-1), ...patch };
}
const order = (items: readonly DecideItem[]) => decideOrder(items, NOW);
const names = (items: readonly DecideItem[]) => order(items).groups.map(group => [group.id, ...group.items.map(row => row.title)]);

describe('Order of the decisions', () => {
  it('puts a date within 24 hours first, then the most held cards, then the longest wait', () => {
    expect(names([
      item('new'), item('one card', { heldCards: 1 }), item('old', { waitingSince: iso(-50) }), item('next week', { dueAt: iso(150) }),
      item('three cards', { heldCards: 3, group: 'stuck' }), item('one older card', { heldCards: 1, waitingSince: iso(-9) }),
      item('tonight', { dueAt: iso(9), heldCards: 9 }), item('overdue', { dueAt: iso(-30) }),
    ])).toEqual([
      ['due', 'overdue', 'tonight'], ['held', 'three cards', 'one older card', 'one card'], ['later', 'old', 'new', 'next week'],
    ]);
  });

  it('gives a whole day until its end on this device', () => {
    const today = item('today', { dueAt: '2026-12-28T00:00:00Z' });
    expect(dueOf(today)).toEqual({ at: new Date(2026, 11, 28, 23, 59, 59, 999), wholeDay: true });
    expect(names([today, item('tomorrow', { dueAt: '2026-12-29T00:00:00Z' })])).toEqual([['due', 'today'], ['later', 'tomorrow']]);
    expect(dueOf(item('broken', { dueAt: 'soon' }))).toBeNull();
    expect(dueOf(item('none'))).toBeNull();
  });

  it('gives more than ten finished results a list of their own', () => {
    const results = (count: number) => Array.from({ length: count }, (_, index) =>
      item(`result ${index}`, { group: 'accept', heldCards: 1, ...(index === 0 ? { ownerReason: { sentence: 'x', selectable: true } } : {}) }));
    expect(order(results(10)).results).toEqual([]);
    expect(order(results(10)).groups[0].items).toHaveLength(10);
    const many = order([...results(11), item('question')]);
    expect(many.results).toHaveLength(11);
    expect(many.groups.map(group => group.id)).toEqual(['later']);
    expect(orderedItems(many)[0].title).toBe('question');
    // The list of results walks through itself, and the cards of the Owner on their own.
    expect(walkFrom(many, many.results[0])).toHaveLength(1);
    expect(walkFrom(many, many.results[1])).toHaveLength(10);
    expect(walkFrom(many, orderedItems(many)[0])).toHaveLength(1);
  });

  it('names the kind of an item in one word', () => {
    expect(kindName(item('a'))).toBe('Question');
    expect(kindName(item('a', { subjectKind: 'record' }))).toBe('Question');
    expect(kindName(item('a', { subjectKind: 'dossier' }))).toBe('Document');
    expect(kindName(item('a', { group: 'accept' }))).toBe('Result');
    expect(kindName(item('a', { group: 'stuck' }))).toBe('Stuck');
    for (const type of ['operator-approval.pending', 'team-rights.ending', 'team-standstill'])
      expect(kindName(item('a', { occurrenceId: `${type}|x`, subjectKind: 'attention' }))).toBe('Permission');
  });

  it('sums the list up in one line', () => {
    const due = [item('a', { dueAt: iso(2) }), item('b', { dueAt: iso(3) })];
    const held = [item('c', { heldCards: 1 }), item('d', { heldCards: 2 })];
    const lead = (...items: DecideItem[]) => decideLead(order(items));
    expect(lead(...due, ...held, item('e'))).toBe('Two due today, work waits for 2 more. The rest can wait.');
    expect(lead(due[0])).toBe('One due today.');
    expect(lead(held[0])).toBe('Work waits for one answer.');
    expect(lead(...held, item('e'))).toBe('Work waits for 2 answers. The rest can wait.');
    expect(lead(item('e'))).toBe('Nothing is urgent.');
    expect(lead()).toBe('Nothing waits for you.');
    expect([1, 5].map(effortText)).toEqual(['About 1 minute', 'About 3 minutes']);
  });
});

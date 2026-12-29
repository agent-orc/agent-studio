import { describe, expect, it } from 'vitest';
import type { DecideItem, DecideQuestion } from '../../../../decide';
import type { TeamMember } from '../../../models/team-brief';
import { adviceOf, adviserOf, dueText, readableFacts, rowText, waitsOf, whyYou } from './decide-text';

const NOW = new Date(2026, 11, 28, 9, 0);
const base: DecideItem = { occurrenceId: 'decision-card.opened|P|A-1', subjectKind: 'card', subjectKey: 'A-1', group: 'questions', title: 'Which path?',
  shortText: '', waitingSince: new Date(2026, 11, 28, 7, 0).toISOString() };
const known = <T>(value: T) => ({ state: 'known', value });

const ASKED_BY = 'persona:member-1/session:77';

function question(patch: Record<string, unknown> = {}, detail: Record<string, unknown> = {}): DecideQuestion {
  return { kind: 'card', item: base, facts: [], options: [{ id: 'yes', label: 'Yes', recommended: true }],
    detail: { requester: known(ASKED_BY), whatWaits: known([]), recommendation: known({ optionId: 'yes', reason: known('It is faster.') }), ...detail },
    ...patch } as unknown as DecideQuestion;
}

describe('Texts of the Decide page', () => {
  it('says what waits in a row, and the age only when nothing waits', () => {
    const now = NOW.getTime();
    expect(rowText(base, now)).toBe('Question · waiting 2 h');
    expect(rowText({ ...base, heldCards: 1, group: 'stuck' }, now)).toBe('Stuck · 1 card waits for it');
    expect(rowText({ ...base, heldCards: 4 }, now)).toBe('Question · 4 cards wait for it');
    expect(rowText({ ...base, group: 'accept', ownerReason: { sentence: 'x', selectable: true } }, now)).toBe('Result · Only you can accept it');
    expect(rowText({ ...base, occurrenceId: 'team-rights.ending|w|x' }, now)).toBe('Permission · Without it the team stops');
  });

  it('names the member that asks in the row, as the reason and behind its recommendation', () => {
    const member = { workspaceId: 'ws-1', instanceId: 'TMI-2', roleId: 'release-manager', name: 'Casey', role: 'Release manager' };
    const item: DecideItem = { ...base, subjectKind: 'team-member-item', member };
    const asked = question({ kind: 'member', item, detail: undefined });
    expect(rowText(item, NOW.getTime())).toBe('Question · asked by Casey, Release manager · waiting 2 h');
    expect(whyYou(asked)).toBe('Asked by Casey, Release manager.');
    expect(adviceOf(asked, [])).toEqual({ member: { ...member, id: member.instanceId }, option: 'Yes', reason: null });
    const casey = { id: 'TMI-2', name: 'Casey', role: 'Release manager' } as TeamMember;
    expect(adviserOf(asked, [casey]), 'the member to talk to').toBe(casey);
    expect(adviserOf(asked, [])).toBeNull();
  });

  it('writes a date with its reason', () => {
    const due = (at: Date | string, dueReason?: string) => dueText({ ...base, dueAt: typeof at === 'string' ? at : at.toISOString(), dueReason }, NOW);
    expect(due(new Date(2026, 11, 29, 9, 0), 'Then the request expires.')).toBe('Until tomorrow, 09:00. Then the request expires.');
    expect(due('2026-12-28T00:00:00Z', 'The question asks for an answer by then.')).toBe('Today. The question asks for an answer by then.');
    expect(due('2027-01-04T00:00:00Z')).toBe('4 January 2027.');
    expect(due(new Date(2026, 11, 27, 18, 30))).toBe('It was due yesterday, 18:30.');
    expect(dueText(base, NOW)).toBeNull();
  });

  it('says why this person is asked, or nothing', () => {
    expect(whyYou(question({}, { requiredDecider: 'owner' }))).toBe('Only the owner can decide this.');
    expect(whyYou(question({}, { requiredDecider: 'role:owner' }))).toBe('Only the owner can decide this.');
    expect(whyYou(question({}, { requiredDecider: 'role:security' }))).toBe('Your role decides this.');
    expect(whyYou(question({}, { requiredDecider: 'local-default' }))).toBe('The question goes to you by name.');
    expect(whyYou(question({}, { requiredDecider: 'operator' }))).toBeNull();
    expect(whyYou(question({ kind: 'elsewhere' }, { requiredDecider: 'owner' }))).toBeNull();
    expect(whyYou(question({ item: { ...base, ownerReason: { sentence: 'There is no proof.', selectable: true } } }))).toBe('There is no proof.');
  });

  it('counts the waiting cards, also when the server names none', () => {
    expect(waitsOf(question())).toBeNull();
    expect(waitsOf(question({}, { whatWaits: known([{ key: 'A-2', title: 'Move the server' }]) }))).toEqual({ text: '1 card', cards: [{ key: 'A-2', title: 'Move the server' }] });
    expect(waitsOf(question({ item: { ...base, heldCards: 3 } }))).toEqual({ text: '3 cards', cards: [] });
  });

  it('names a member behind a recommendation, never a machine name', () => {
    const sam = { id: 'member-1', name: 'Sam', role: 'Operations lead' } as TeamMember;
    expect(adviceOf(question(), [sam])).toEqual({ member: sam, option: 'Yes', reason: 'It is faster.' });
    const byRole = question({}, { requester: known(ASKED_BY.replace('member-1', 'operations-lead')) });
    expect(adviceOf(byRole, [sam])?.member).toBe(sam);
    expect(adviserOf(question(), [sam])).toBe(sam);
    expect(adviceOf(byRole, [sam, { ...sam, id: 'member-2', name: 'Kim' }])?.member, 'two members share the role').toBeNull();
    expect(adviceOf(question(), [])).toEqual({ member: null, option: 'Yes', reason: 'It is faster.' });
    expect(adviceOf(question({ options: [{ id: 'yes', label: 'Yes' }] }), [sam])).toBeNull();
    const facts = [{ label: 'Card', value: 'A-1' }, { label: 'Asked by', value: ASKED_BY }, { label: 'Asked by', value: 'Release team' }, { label: 'Goal', value: 'Restore' }];
    expect(readableFacts(question({ facts })).map(fact => fact.value)).toEqual(['Release team', 'Restore']);
  });
});

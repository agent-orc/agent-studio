import type { TeamRelation } from '../team-editor.model';
import type { TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import { framedTiers, rosterMembers, rosterTiers, type RosterMember } from './team-roster.model';

describe('Team chart tiers', () => {
  const agent = (id: string): RosterMember => ({ id, name: id, role: id, card: {} as TeamMemberCard });

  const owner: RosterMember = { id: 'owner', name: 'Robin', role: 'Owner', card: null };
  const reports = (from: string, to: string): TeamRelation => ({ kind: 'reports-to', from, to });
  const rows = (members: RosterMember[], relations: TeamRelation[]) =>
    rosterTiers(members, relations).map(tier => [tier.label, tier.members.map(member => member.id)]);

  it('orders the rows by the distance to the Owner', () => {
    expect(rows([...['e', 'a', 'b', 'c', 'd'].map(agent), owner],
      [reports('a', 'owner'), reports('b', 'owner'), reports('c', 'owner'), reports('d', 'b'), reports('e', 'b')])).toEqual([
      ['Owner', ['owner']],
      ['Reports to Robin', ['a', 'b', 'c']],
      ['Reports to b', ['e', 'd']],
    ]);
  });

  it('names the level when the members of a row have different managers, and keeps their reports together', () => {
    const tiers = rosterTiers([owner, ...['a', 'b', 'x', 'y', 'z'].map(agent)],
      [reports('a', 'owner'), reports('b', 'owner'), reports('x', 'b'), reports('y', 'a'), reports('z', 'b')]);
    expect(tiers[2]).toMatchObject({ label: 'Level 3', groups: [
      { label: 'Reports to a', members: [{ id: 'y' }] },
      { label: 'Reports to b', members: [{ id: 'x' }, { id: 'z' }] },
    ] });
    expect(framedTiers(tiers, 3)).toEqual([false, false, false]);
    expect(framedTiers(tiers, 2)).toEqual([false, false, true]);
  });

  it('puts members without a relation into the last row', () => {
    expect(rows([agent('free'), owner, agent('a')], [reports('a', 'owner'), { kind: 'second-opinion-for', from: 'free', to: 'a' }])).toEqual([
      ['Owner', ['owner']], ['Reports to Robin', ['a']], ['No reporting line', ['free']],
    ]);
  });

  it('ends for a cycle and shows its members once, inside or outside the line to the Owner', () => {
    expect(rows([owner, agent('a'), agent('b')], [reports('a', 'b'), reports('b', 'a')])).toEqual([
      ['Owner', ['owner']], ['Not linked to the Owner', ['a', 'b']],
    ]);
    expect(rows([owner, agent('a'), agent('b')], [reports('a', 'b'), reports('b', 'a'), reports('a', 'owner')])).toEqual([
      ['Owner', ['owner']], ['Reports to Robin', ['a']], ['Reports to a', ['b']],
    ]);
  });

  it('makes no statement about reporting lines while the team definition is not known', () => {
    expect(rows([agent('a')], [])).toEqual([['Members', ['a']]]);
  });

  it('retains the role key for a legacy activation and uses instance identity when present', () => {
    const card = (id: string, instanceId?: string) => ({
      entry: { id, title: 'Review', aspect: 'review', descriptor: {}, activation: { instanceId, name: 'Avery' } },
    }) as TeamMemberCard;
    expect(rosterMembers([card('review'), card('review-east', 'person-east')], null).map(row => row.id))
      .toEqual(['review', 'person-east']);
  });
});

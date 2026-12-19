import type { TeamRelation } from '../team-editor.model';
import type { TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import { rosterMembers, rosterTiers, type RosterMember } from './team-roster.model';

describe('Team chart tiers', () => {
  const agent = (id: string): RosterMember => ({ id, name: id, role: id, card: {} as TeamMemberCard });

  it('uses reporting targets for leads and department identities for the departments tier', () => {
    const owner = { id: 'owner', name: 'Owner', role: 'Owner', card: null };
    const [lead, reviewer, department, unassigned] = ['lead', 'reviewer', 'department', 'unassigned'].map(agent);
    const relations: TeamRelation[] = [
      { kind: 'reports-to', from: 'lead', to: 'owner' },
      { kind: 'reports-to', from: 'reviewer', to: 'lead' },
      { kind: 'reports-to', from: 'department', to: 'lead' },
      { kind: 'second-opinion-for', from: 'reviewer', to: 'unassigned' },
    ];
    expect(rosterTiers([reviewer, department, owner, unassigned, lead], relations, new Set(['department']))).toEqual([
      { label: 'Owner', members: [owner] },
      { label: 'Lead', members: [lead] },
      { label: 'Members', members: [reviewer, unassigned] },
      { label: 'Departments', members: [department] },
    ]);
  });

  it('retains the role key for a legacy activation and uses instance identity when present', () => {
    const card = (id: string, instanceId?: string) => ({
      entry: { id, title: 'Review', aspect: 'review', descriptor: {}, activation: { instanceId, name: 'Avery' } },
    }) as TeamMemberCard;
    expect(rosterMembers([card('review'), card('review-east', 'person-east')], null).map(row => row.id))
      .toEqual(['review', 'person-east']);
  });
});

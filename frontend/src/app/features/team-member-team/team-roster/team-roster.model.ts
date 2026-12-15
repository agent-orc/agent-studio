import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TeamEditorState, TeamRelation } from '../team-editor.model';
import type { TeamMemberCard } from '../team-member-team-view/team-member-team.model';

const OWNER_ID = 'owner';

export const MEMBER_STATES: Record<string, { label: string; tone: StatusTone }> = {
  active: { label: 'Active', tone: 'success' },
  shadow: { label: 'Shadow', tone: 'info' },
  inactive: { label: 'Not activated', tone: 'neutral' },
  paused: { label: 'Paused', tone: 'warning' },
  retired: { label: 'Retired', tone: 'neutral' },
};

export interface RosterMember {
  id: string;
  name: string;
  role: string;
  card: TeamMemberCard | null;
}

export function rosterMembers(cards: readonly TeamMemberCard[], team: TeamEditorState | null): RosterMember[] {
  return [
    ...(team ? [{ id: OWNER_ID, name: team.owner, role: 'Owner', card: null }] : []),
    ...cards.map(card => {
      const entry = card.entry;
      const member = entry.activation!;
      return {
        id: member.instanceId ?? entry.id,
        name: member.name || entry.title,
        role: entry.descriptor.title || entry.aspect || entry.title,
        card,
      };
    }),
  ];
}

export function rosterTiers(members: readonly RosterMember[], relations: readonly TeamRelation[], departments: ReadonlySet<string>) {
  const managers = new Set(relations.filter(relation => relation.kind === 'reports-to').map(relation => relation.to));
  const owner: RosterMember[] = [];
  const lead: RosterMember[] = [];
  const others: RosterMember[] = [];
  const department: RosterMember[] = [];
  for (const member of members) {
    if (!member.card) owner.push(member);
    else if (departments.has(member.id)) department.push(member);
    else if (managers.has(member.id)) lead.push(member);
    else others.push(member);
  }
  return [
    { label: 'Owner', members: owner },
    { label: 'Lead', members: lead },
    { label: 'Members', members: others },
    { label: 'Departments', members: department },
  ].filter(tier => tier.members.length);
}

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

export const PERMISSION_ENDED = { label: 'Permission ended', tone: 'warning' } as const;
export const SESSIONS_FAIL = { label: 'Sessions fail', tone: 'warning' } as const;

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

/** The members of one row who have the same managers in the row above. */
interface RosterGroup {
  /** Stable while the managers stay the same, also when the members change their order. */
  key: string;
  managers: string[];
  label: string;
  members: RosterMember[];
}

export interface RosterTier {
  key: string;
  label: string;
  groups: RosterGroup[];
  members: RosterMember[];
  /** Set for the members whose reporting line does not end at the Owner. */
  detached: boolean;
}

function rosterTier(tierKey: string, members: readonly RosterMember[], managersOf: (id: string) => string[], names: ReadonlyMap<string, string>,
  title: (groups: RosterGroup[]) => string, detached = false): RosterTier {
  const groups = new Map<string, RosterGroup>();
  for (const member of members) {
    const managers = managersOf(member.id);
    const key = JSON.stringify(managers);
    const group = groups.get(key) ?? { key, managers, members: [],
      label: 'Reports to ' + managers.map(id => names.get(id) ?? id).join(' and ') };
    group.members.push(member);
    groups.set(key, group);
  }
  const rows = [...groups.values()];
  return { key: tierKey, label: title(rows), groups: rows, members: rows.flatMap(group => group.members), detached };
}

/** Rows by the distance to the Owner along `reports-to`; every member is placed once. */
export function rosterTiers(members: readonly RosterMember[], relations: readonly TeamRelation[]): RosterTier[] {
  const names = new Map(members.map(member => [member.id, member.name]));
  const managers = new Map<string, Set<string>>();
  for (const { kind, from, to } of relations) {
    if (kind === 'reports-to' && from !== to) managers.set(from, (managers.get(from) ?? new Set()).add(to));
  }
  const tiers: RosterTier[] = [];
  let row = members.filter(member => !member.card);
  let left = members.filter(member => member.card);
  const hasOwner = row.length > 0;
  let above: RosterMember[] = [];
  while (row.length) {
    const upper = above;
    const tier = rosterTier(`level-${tiers.length + 1}`, row, id => upper.filter(manager => managers.get(id)?.has(manager.id)).map(manager => manager.id), names,
      groups => !tiers.length ? 'Owner' : groups.length === 1 ? groups[0].label : `Level ${tiers.length + 1}`);
    tiers.push(tier);
    above = tier.members;
    row = above.flatMap(manager => {
      const reports = left.filter(member => managers.get(member.id)?.has(manager.id));
      left = left.filter(member => !reports.includes(member));
      return reports;
    });
  }
  const detached = left.filter(member => managers.has(member.id));
  if (detached.length) tiers.push(rosterTier('detached', detached, id => [...managers.get(id)!], names, () => 'Not linked to the Owner', true));
  const unassigned = left.filter(member => !managers.has(member.id));
  // Without the Owner the team definition is not known, so nothing can be said about reporting lines.
  if (unassigned.length) tiers.push(rosterTier('unassigned', unassigned, () => [], names, () => hasOwner ? 'No reporting line' : 'Members'));
  return tiers;
}

/** A row that cannot show its reporting lines card by card stands in a frame, with a label per manager. */
export function framedTiers(tiers: readonly RosterTier[], cardsPerLine: number): boolean[] {
  const framed: boolean[] = [];
  for (const [index, tier] of tiers.entries()) {
    framed.push(tier.detached || tier.members.length > cardsPerLine || (tier.groups.length > 1 && framed[index - 1]));
  }
  return framed;
}

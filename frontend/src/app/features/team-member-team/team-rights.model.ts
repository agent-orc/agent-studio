/** How long the rights of a team last, as the server names it (`permissionDuration`). */
export type TeamRightsDuration = '7-days' | '30-days' | '90-days' | 'until-ended';

export const TEAM_RIGHTS_DURATIONS: readonly { value: TeamRightsDuration; label: string; renew: string }[] = [
  { value: '7-days', label: '7 days', renew: 'Renew for 7 days' },
  { value: '30-days', label: '30 days', renew: 'Renew for 30 days' },
  { value: '90-days', label: '90 days', renew: 'Renew for 90 days' },
  { value: 'until-ended', label: 'Until I end them', renew: 'Renew now' },
];

/** The rights of the serving members as the team list answers them. */
export interface TeamRights {
  /** The first end among the dated rights; a past time means a member already lost them. */
  endsAt: string | null;
  duration: TeamRightsDuration;
  untilEnded: boolean;
  /** Names of the members whose rights paused after 30 days without a completed run. */
  paused: readonly string[];
}

export const NO_TEAM_RIGHTS: TeamRights = { endsAt: null, duration: '7-days', untilEnded: false, paused: [] };

/** "Quinn", "Quinn and Mara", "Quinn, Mara and 3 more". */
export function memberNames(names: readonly string[]): string {
  if (names.length < 3) return names.join(' and ');
  return `${names[0]}, ${names[1]} and ${names.length - 2} more`;
}

/** The fields of the team list that describe the rights; an older server leaves the later ones out. */
export interface TeamRightsList {
  permissionEndsAtUtc?: string | null;
  permissionDuration?: TeamRightsDuration;
  permissionUntilEnded?: boolean;
  pausedPermissions?: readonly { instanceId: string }[];
}

export function teamRights(list: TeamRightsList, members: readonly { id: string; label: string }[]): TeamRights {
  return {
    endsAt: list.permissionEndsAtUtc ?? null,
    duration: list.permissionDuration ?? '7-days',
    untilEnded: !!list.permissionUntilEnded,
    paused: (list.pausedPermissions ?? []).map(grant => members.find(member => member.id === grant.instanceId)?.label ?? 'a member'),
  };
}

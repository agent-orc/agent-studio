/** How long the rights of a team last, as the server names it (`permissionDuration`). */
export type TeamRightsDuration = '7-days' | '30-days' | '90-days' | 'until-ended';

export const TEAM_RIGHTS_DURATIONS: readonly { value: TeamRightsDuration; label: string; renew: string }[] = [
  { value: '7-days', label: '7 days', renew: 'Renew for 7 days' },
  { value: '30-days', label: '30 days', renew: 'Renew for 30 days' },
  { value: '90-days', label: '90 days', renew: 'Renew for 90 days' },
  { value: 'until-ended', label: 'Until I end them', renew: 'Renew now' },
];

interface TeamStandstillCase {
  kind: 'permission-ended' | 'permission-ending' | 'sessions-failed';
  /** One sentence for the owner, written by the server. */
  text: string;
  instanceIds: readonly string[];
}

/** AGT-5391: why members of a workspace's team stand still. Needs you and the Team page read the same facts. */
export interface TeamStandstill {
  workspaceId: string;
  workspaceName: string;
  cases: readonly TeamStandstillCase[];
  sinceUtc: string;
  lastCompletedAtUtc: string | null;
  lastCompletedText: string;
  renewalDuration: TeamRightsDuration;
  canRenew: boolean;
}

export function standsStillFor(standstill: TeamStandstill | null | undefined, kind: TeamStandstillCase['kind'], instanceId: string): boolean {
  return !!standstill?.cases.some(entry => entry.kind === kind && entry.instanceIds.includes(instanceId));
}

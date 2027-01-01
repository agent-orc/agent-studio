/** The six roles of the morning round, in the order in which they stand and speak. */
export const ROUND_ROLE_TITLES = [
  { id: 'chief-of-staff', title: 'Chief of staff' },
  { id: 'release-manager', title: 'Release manager' },
  { id: 'deployment-hosting', title: 'Deployment and hosting' },
  { id: 'quality-lead', title: 'Quality lead' },
  { id: 'review-lead', title: 'Review' },
  { id: 'cost-controller', title: 'Cost controller' },
] as const;

export type RoundRoleId = (typeof ROUND_ROLE_TITLES)[number]['id'];

/** What decides who speaks for a role; the fields of `GET /api/workspaces/{id}/team-members/instances`. */
export interface SeatCandidate {
  readonly teamMemberId: string;
  readonly roleId?: string | null;
  readonly place?: { readonly kind: string; readonly id: string } | null;
  readonly state: string;
}

/** A member in its first report period (`shadow`) already works and reports. */
const WORKING = new Set(['active', 'shadow']);

/** The working member of a role that is placed in the project, else the one placed in the workspace; as in `RoundTeam.MemberOf` of the server. */
export function seatHolder<T extends SeatCandidate>(roleId: string, projectId: string, instances: readonly T[]): T | null {
  const working = instances.filter(instance => (instance.roleId ?? instance.teamMemberId) === roleId && WORKING.has(instance.state));
  return working.find(instance => instance.place?.kind === 'project' && instance.place.id === projectId)
    ?? working.find(instance => !instance.place || instance.place.kind === 'workspace') ?? null;
}

/** The drawn portrait of a role; it is only ever shown through `<img>`. */
export function portraitOf(role: { readonly id: RoundRoleId }): string {
  return `assets/portraits/${role.id}.svg`;
}

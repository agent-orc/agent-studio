import { ROUND_ROLE_TITLES, seatHolder } from '../../../domain/morning-round/round-roles';
import { lookHref } from '../../../domain/team/team-presentation';
import { teamHref } from '../../../core/navigation/studio-route';
import { withRouteSegment } from '../../../core/navigation/url-hash.util';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../../models/task.model';

/** What a page knows of a member it names. */
export interface MemberRef {
  /** Instance id of the member; a decision record puts "team-member:" before it. */
  readonly id: string;
  readonly name: string;
  readonly workspaceId?: string | null;
  /** Id or name of the project the page is about; the member's own project comes first. */
  readonly project?: string | null;
}

/** The fields read from `GET /api/workspaces/{id}/team-members/instances`. */
export interface MemberInstance {
  readonly teamMemberId: string;
  readonly instanceId?: string | null;
  readonly roleId?: string | null;
  readonly name?: string | null;
  readonly state: string;
  readonly place?: { readonly kind: string; readonly id: string } | null;
  readonly presentation?: { readonly portraitUrl?: string | null } | null;
}

/** Where a member works. */
export interface MemberPlace {
  readonly id: string;
  readonly name: string;
  readonly workspaceId: string;
  readonly roleId: string;
  readonly portraitUrl: string | null;
  /** The project whose round the member speaks in, else the one it works for; null when the workspace has none. */
  readonly project: { readonly id: string; readonly name: string } | null;
  /** Whether the round of `project` has the text of this member, not of another one with the same role. */
  readonly speaks: boolean;
  /** The team file that names the member. */
  readonly teamId: string;
}

const idOf = (member: MemberRef): string => member.id.replace(/^team-member:/, '');

const roleOf = (instance: MemberInstance): string => instance.roleId ?? instance.teamMemberId;

const named = (project: RegistryProjectSummary, wanted: string) =>
  [project.id, project.displayName].some(value => value.toLowerCase() === wanted.toLowerCase());

/** The workspace the page names, else the one with its project, else the default one. */
export function workspaceOf(member: MemberRef, workspaces: readonly RegistryWorkspaceListItem[]): RegistryWorkspaceListItem | null {
  const { workspaceId, project } = member;
  if (workspaceId) return workspaces.find(workspace => workspace.id === workspaceId) ?? null;
  return (project && workspaces.find(workspace => workspace.projects.some(entry => named(entry, project))))
    || (workspaces.find(workspace => workspace.isDefault) ?? workspaces[0] ?? null);
}

/** Null when the workspace does not know the member. */
export function placeOf(member: MemberRef, workspace: RegistryWorkspaceListItem, instances: readonly MemberInstance[]): MemberPlace | null {
  const id = idOf(member);
  const projects = workspace.projects.filter(project => !project.archived);
  const shown = projects.find(entry => member.project && named(entry, member.project));
  // An id of a role stands for every member with it; then the one of the page's project is meant.
  const sharing = instances.filter(entry => entry.teamMemberId === id);
  const instance = instances.find(entry => entry.instanceId === id)
    ?? (shown && sharing.length > 1 ? seatHolder(roleOf(sharing[0]), shown.id, sharing) : null) ?? sharing[0];
  if (!instance) return null;
  const own = instance.place?.kind === 'project' ? instance.place.id : null;
  const roleId = roleOf(instance);
  // A member of the workspace speaks in the round of every project that has none of its own for the role.
  const candidates = own ? projects.filter(entry => entry.id === own) : [...(shown ? [shown] : []), ...projects];
  const seat = ROUND_ROLE_TITLES.some(role => role.id === roleId)
    ? candidates.find(entry => seatHolder(roleId, entry.id, instances) === instance) : undefined;
  const project = seat ?? candidates[0];
  return {
    id: instance.instanceId ?? instance.teamMemberId, name: instance.name?.trim() || member.name, workspaceId: workspace.id,
    roleId, portraitUrl: instance.presentation?.portraitUrl ?? null,
    project: project ? { id: project.id, name: project.displayName } : null, speaks: !!seat, teamId: own ?? workspace.id,
  };
}

/** The pages the menu leads to. */
export function memberHref(page: 'report' | 'team' | 'look', member: MemberRef, place: MemberPlace | null, owner: boolean): string {
  const hash = window.location.hash;
  if (page === 'look' && place) return lookHref(place.teamId, place.id);
  // Only the Owner reads the round, and its page of a role shows who speaks there; the page of the member has its own reports.
  if (page === 'report' && owner && place?.project && place.speaks) {
    return withRouteSegment(hash, `/apps/morning-round/${encodeURIComponent(place.project.id)}/${place.roleId}`);
  }
  return teamHref({ kind: 'team', teamMemberId: place?.id ?? idOf(member), workspaceId: place?.workspaceId ?? member.workspaceId ?? undefined }, hash);
}

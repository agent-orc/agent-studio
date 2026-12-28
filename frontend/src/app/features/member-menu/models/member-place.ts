import { ROUND_ROLE_TITLES } from '../../../domain/morning-round/round-roles';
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
  /** The project whose round the member speaks in; null when the workspace has none. */
  readonly project: { readonly id: string; readonly name: string } | null;
  /** The team file that names the member. */
  readonly teamId: string;
}

const idOf = (member: MemberRef): string => member.id.replace(/^team-member:/, '');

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
  const instance = instances.find(entry => entry.instanceId === id) ?? instances.find(entry => entry.teamMemberId === id);
  if (!instance) return null;
  const own = instance.place?.kind === 'project' ? instance.place.id : null;
  const projects = workspace.projects.filter(project => !project.archived);
  // A member of the workspace speaks in the round of every project that has none of its own for the role.
  const project = own ? projects.find(entry => entry.id === own)
    : projects.find(entry => member.project && named(entry, member.project)) ?? projects[0];
  return {
    id: instance.instanceId ?? instance.teamMemberId, name: instance.name?.trim() || member.name, workspaceId: workspace.id,
    roleId: instance.roleId ?? instance.teamMemberId, portraitUrl: instance.presentation?.portraitUrl ?? null,
    project: project ? { id: project.id, name: project.displayName } : null, teamId: own ?? workspace.id,
  };
}

export const inRound = (place: MemberPlace): boolean => ROUND_ROLE_TITLES.some(role => role.id === place.roleId);

/** The pages the menu leads to. */
export function memberHref(page: 'report' | 'team' | 'look', member: MemberRef, place: MemberPlace | null, owner: boolean): string {
  const hash = window.location.hash;
  if (page === 'look' && place) return lookHref(place.teamId, place.id);
  // Only the Owner reads the round; the page of the member has its reports for everybody.
  if (page === 'report' && owner && place?.project && inRound(place)) {
    return withRouteSegment(hash, `/apps/morning-round/${encodeURIComponent(place.project.id)}/${place.roleId}`);
  }
  return teamHref({ kind: 'team', teamMemberId: place?.id ?? idOf(member), workspaceId: place?.workspaceId ?? member.workspaceId ?? undefined }, hash);
}

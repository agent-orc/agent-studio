import { ROUND_ROLE_TITLES } from '../../../../domain/morning-round/round-roles';
import type { MemberPresentation, TeamPresentationStyle } from '../../../../domain/team/team-presentation';
import type { RegistryWorkspaceListItem } from '../../../../models/task.model';
import type { LookDefinition, LookMember } from './look-draft';

/** A team the page can open: the one of a project or the one of a workspace. */
export interface LookTeam {
  /** The id of the project or workspace, also in the address. */
  readonly id: string;
  readonly name: string;
  readonly workspaceId: string;
  /** Start of the routes of this team. */
  readonly root: string;
}

/** The fields read from `POST .../team/load`. */
export interface LookTeamState {
  readonly definition: LookDefinition;
  readonly version: string | null;
  readonly members: readonly { readonly id: string; readonly name: string; readonly roleId: string; readonly role: string }[];
  readonly roles: readonly { readonly id: string; readonly title: string }[];
  /** False while this installation does not write look and voice. */
  readonly savesPresentation?: boolean;
}

/** One entry of `POST .../team/presentation/versions`. */
export interface LookVersion {
  readonly version: string;
  readonly atUtc: string;
  readonly person: string;
  readonly style: TeamPresentationStyle | null;
  readonly members: Readonly<Record<string, MemberPresentation>>;
}

/** The teams of the active projects, each workspace first with its own; the workspace chosen on this device leads. */
export function lookTeams(workspaces: readonly RegistryWorkspaceListItem[], chosenWorkspace: string | null): LookTeam[] {
  const place = (workspace: RegistryWorkspaceListItem) => workspace.id === chosenWorkspace ? 0 : workspace.isDefault ? 1 : 2;
  return [...workspaces].sort((a, b) => place(a) - place(b)).flatMap(workspace => [
    ...workspace.projects.filter(project => !project.archived).map(project => ({
      id: project.id, name: project.displayName, workspaceId: workspace.id, root: `/api/projects/${encodeURIComponent(project.id)}/team`,
    })),
    { id: workspace.id, name: `${workspace.displayName} (workspace)`, workspaceId: workspace.id, root: `/api/workspaces/${encodeURIComponent(workspace.id)}/team` },
  ]);
}

/** The members of the team, the six core roles first and in the order of the morning round. */
export function lookMembers(state: LookTeamState): LookMember[] {
  const order = (roleId: string) => {
    const at = ROUND_ROLE_TITLES.findIndex(role => role.id === roleId);
    return at < 0 ? ROUND_ROLE_TITLES.length : at;
  };
  return state.definition.members
    .flatMap(id => state.members.find(member => member.id === id) ?? [])
    .sort((a, b) => order(a.roleId) - order(b.roleId))
    .map(({ id, name, roleId, role }, place) => ({ id, name, roleId, role, place }));
}

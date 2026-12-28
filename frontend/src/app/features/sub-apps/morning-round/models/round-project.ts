import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import type { RegistryWorkspaceListItem } from '../../../../models/task.model';
import { SETUP } from './round-address';

/** One project the round can show. */
export interface RoundProject {
  readonly id: string;
  readonly name: string;
  readonly shortCode: string;
  readonly workspaceId: string;
  readonly workspaceName: string;
  /** Its segment in the address: the name, or the id when the name has no segment of its own. */
  readonly segment: string;
}

/** The active projects, those of the workspace chosen on this device first, then the default workspace. */
export function roundProjects(workspaces: readonly RegistryWorkspaceListItem[], chosenWorkspace: string | null): RoundProject[] {
  const place = (workspace: RegistryWorkspaceListItem) => workspace.id === chosenWorkspace ? 0 : workspace.isDefault ? 1 : 2;
  const rows = [...workspaces].sort((a, b) => place(a) - place(b)).flatMap(workspace => workspace.projects
    .filter(project => !project.archived)
    .map(project => ({ project, workspace, slug: studioProjectSlug(project.displayName) })));
  return rows.map(({ project, workspace, slug }) => ({
    id: project.id, name: project.displayName, shortCode: project.shortCode,
    workspaceId: workspace.id, workspaceName: workspace.displayName,
    segment: slug && slug !== SETUP && rows.filter(row => row.slug === slug).length === 1 ? slug : project.id,
  }));
}

/** The project an address names by segment, id, short code or name. */
export function findRoundProject(projects: readonly RoundProject[], segment: string): RoundProject | null {
  const wanted = segment.toLowerCase();
  return projects.find(project => project.segment.toLowerCase() === wanted || project.id.toLowerCase() === wanted)
    ?? projects.find(project => project.shortCode?.toLowerCase() === wanted || project.name.toLowerCase() === wanted) ?? null;
}

/** The address of a page of the round, also from a Studio page; the filters of other surfaces stay in it. */
export function roundHref(project: RoundProject, page: string): string {
  return withRouteSegment(window.location.hash, `/apps/morning-round/${encodeURIComponent(project.segment)}/${page}`);
}

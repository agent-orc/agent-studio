import { ROUND_ROLES } from './round-role';

/** The page with all six people. */
export const ALL = 'all';
/** The page that sends the answers. */
export const MINUTES = 'minutes';
/** Schedule and skills, for the Owner. */
export const SETUP = 'setup';

/** What the segments after `#/apps/morning-round` name. */
export interface RoundAddress {
  /** Null while the address names no project. */
  readonly project: string | null;
  readonly page: string;
  /** The role whose skill is open on the page "Schedule and skills"; null for the shared one. */
  readonly member: string | null;
}

const isRole = (segment: string | undefined) => ROUND_ROLES.some(role => role.id === segment);

const isPage = (segment: string) => segment === ALL || segment === MINUTES || segment === SETUP || isRole(segment);

/**
 * `<project>/<page>` or `<project>/setup[/<role>]`. Without a project, `<page>` and
 * `setup[/<role>]` belong to the one shown last, unless a project has that name
 * (`isProject`, false for all while the projects are not read).
 */
export function parseRoundAddress(subPath: readonly string[], isProject: (segment: string) => boolean): RoundAddress {
  const [first, second] = subPath;
  const bare = first !== undefined && isPage(first) && (!second || first === SETUP) && !isProject(first);
  const [page, member] = bare ? subPath : subPath.slice(1);
  const project = bare ? null : first ?? null;
  if (page === SETUP) return { project, page, member: isRole(member) ? member : null };
  return { project, page: page === MINUTES || isRole(page) ? page : ALL, member: null };
}

/** The complete address of a page. The setup names no project, unless one is called "Setup" (`setupTaken`). */
export function roundSubPath(project: string, page: string, member: string | null, setupTaken: boolean): string[] {
  return page === SETUP ? [...(setupTaken ? [project] : []), SETUP, ...(member ? [member] : [])] : [project, page];
}

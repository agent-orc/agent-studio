import { ROUND_ROLES } from './round-role';

/** The page with all six people. */
export const ALL = 'all';
/** The page that sends the answers. */
export const MINUTES = 'minutes';
/** Schedule and skills; its address starts with this word and names no project. */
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

/** `<project>/<page>`, `setup[/<role>]`, or `<project>/setup[/<role>]` for a link that also names the project. */
export function parseRoundAddress(subPath: readonly string[]): RoundAddress {
  const [project, rest] = subPath[0] === SETUP ? [null, subPath] : [subPath[0] ?? null, subPath.slice(1)];
  const [page, member] = rest;
  if (page === SETUP) return { project, page, member: isRole(member) ? member : null };
  return { project, page: page === MINUTES || isRole(page) ? page : ALL, member: null };
}

/** The complete address of a page. */
export function roundSubPath(project: string, page: string, member: string | null = null): string[] {
  return page === SETUP ? [SETUP, ...(member ? [member] : [])] : [project, page];
}

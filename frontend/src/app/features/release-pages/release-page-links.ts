import { routeSegmentOf } from '../../core/navigation/url-hash.util';
import { buildWikiRouteHash } from '../project-detail/components/project-wiki-section/wiki-deep-link';
import { dossierRoute } from '../../services/dossier-reference.util';
import type { ReleaseChangedPath, ReleasePagePlan, ReleasePagesView } from './release-pages.model';

/** The Project Hub section of release pages: `#/projects/<ID>/releases`. */
export const RELEASES_SECTION = 'releases';

export interface ReleaseRouteTarget {
  version: string | null;
  view: ReleasePagesView;
}

/**
 * Canonical release route: `#/projects/<ID>/releases?version=<v>[&view=notes]`,
 * `?view=changelog` for the project changelog. The hub keeps the query of its
 * section, as Deploy keeps `?view=`. `#/projects/<ID>/releases/<v>` is
 * accepted and rewritten to it.
 */
export function releasePagesHref(projectRef: string, target: Partial<ReleaseRouteTarget> = {}): string {
  const query = new URLSearchParams();
  if (target.version) query.set('version', target.version);
  if (target.view === 'notes' || target.view === 'changelog') query.set('view', target.view);
  const suffix = query.toString();
  return `#/projects/${encodeURIComponent(projectRef)}/${RELEASES_SECTION}${suffix ? `?${suffix}` : ''}`;
}

/** Reads the version and view of a release route; any other hash reads as the list. */
export function readReleaseRoute(hash: string): ReleaseRouteTarget {
  const route = routeSegmentOf(hash) ?? '';
  const queryIndex = route.indexOf('?');
  const path = (queryIndex >= 0 ? route.slice(0, queryIndex) : route).split('/').filter(Boolean);
  const query = new URLSearchParams(queryIndex >= 0 ? route.slice(queryIndex + 1) : '');
  if (path[0] !== 'projects' || path[2] !== RELEASES_SECTION) return { version: null, view: 'list' };
  const version = nonBlank(query.get('version')) ?? (path[3] ? safeDecode(path[3]) : null);
  const requested = query.get('view');
  if (requested === 'changelog') return { version: null, view: 'changelog' };
  if (!version) return { version: null, view: 'list' };
  return { version, view: requested === 'notes' ? 'notes' : 'release' };
}

export function cardHref(key: string): string {
  return `#/tasks/${encodeURIComponent(key)}`;
}

/** The Dossier of a plan, or its entry document when the Dossier has no id. */
export function planHref(projectRef: string, plan: ReleasePagePlan): string | null {
  if (plan.dossierId) return dossierRoute(projectRef, plan.dossierId);
  return plan.dossierPath ? wikiHref(projectRef, plan.dossierPath) : null;
}

/** The page of a plan's entry document. */
export function planDocumentHref(projectRef: string, plan: ReleasePagePlan): string | null {
  return plan.dossierPath ? wikiHref(projectRef, plan.dossierPath) : null;
}

/** Where the Studio shows a changed document, instruction or teamMember; null when it has no page. */
export function changedPathHref(projectRef: string, change: Pick<ReleaseChangedPath, 'link' | 'linkTarget'>): string | null {
  switch (change.link) {
    case 'wiki': return change.linkTarget ? buildWikiRouteHash(encodeURIComponent(projectRef), { kind: 'page', relPath: change.linkTarget }) : null;
    case 'steering': return `#/projects/${encodeURIComponent(projectRef)}/steering`;
    case 'prompts': return `#/projects/${encodeURIComponent(projectRef)}/prompts`;
    case 'team-member': return change.linkTarget ? teamMemberHref(change.linkTarget) : null;
    default: return null;
  }
}

export function teamMemberHref(teamMemberId: string): string {
  return `#/workspace/team/${encodeURIComponent(teamMemberId)}`;
}

function wikiHref(projectRef: string, repoPath: string): string {
  return buildWikiRouteHash(encodeURIComponent(projectRef), { kind: 'page', relPath: repoPath.replace(/^docs\//i, '') });
}

function nonBlank(value: string | null): string | null {
  return value?.trim() ? value.trim() : null;
}

function safeDecode(value: string): string | null {
  try { return decodeURIComponent(value); } catch { return null; }
}

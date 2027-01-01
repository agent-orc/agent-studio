import type { WikiFileSaveResult } from '../../../../models/project-docs.model';

export type WikiViewerTab = 'doc' | 'report' | 'source' | 'edit';

/** Per-project wiki layout and selection persisted in localStorage. */
export interface WikiPersistedState {
  navCollapsed?: boolean;
  openedRel?: string | null;
  viewerTab?: WikiViewerTab;
  navWidth?: number;
  contextWidth?: number;
  expandedIds?: string[];
}

export function wikiSafeViewerTab(value: unknown): WikiViewerTab {
  return value === 'source' || value === 'doc' || value === 'report' || value === 'edit'
    ? value
    : 'doc';
}

export function wikiSafeReportAnchor(anchor: string | null): string | null {
  if (!anchor) return null;
  const clean = anchor.trim().toLowerCase();
  return /^[a-z0-9-]+$/.test(clean) ? clean : null;
}

function wikiReadStoredExpandedIds(value: unknown): string[] | undefined {
  if (!Array.isArray(value)) return undefined;
  return value.filter((item): item is string => typeof item === 'string' && item.trim().length > 0);
}

/** Visible save result text: "Committed on <branch> at <sha>" or "Saved". */
export function wikiSaveResultLabel(saved: WikiFileSaveResult): string {
  let label = saved.changed ? 'Committed' : 'Saved';
  if (saved.branch) label += ` on ${saved.branch}`;
  if (saved.sha) label += ` at ${saved.sha.slice(0, 7)}`;
  return label;
}

export function readWikiState(projectName: string): WikiPersistedState | null {
  try {
    const raw = globalThis.localStorage?.getItem(wikiStorageKey(projectName));
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<WikiPersistedState>;
    return {
      navCollapsed: parsed.navCollapsed === true,
      openedRel: typeof parsed.openedRel === 'string' && parsed.openedRel.trim() ? parsed.openedRel : null,
      viewerTab: wikiSafeViewerTab(parsed.viewerTab),
      navWidth: readStoredWidth(parsed.navWidth),
      contextWidth: readStoredWidth(parsed.contextWidth),
      expandedIds: wikiReadStoredExpandedIds(parsed.expandedIds),
    };
  } catch {
    return null;
  }
}

export function writeWikiState(projectName: string, state: WikiPersistedState): void {
  try {
    globalThis.localStorage?.setItem(wikiStorageKey(projectName), JSON.stringify(state));
  } catch {
    /* persistence is a convenience; the wiki keeps working without storage */
  }
}

function wikiStorageKey(projectName: string): string {
  return `atp.projectWiki.v1.${encodeURIComponent(projectName)}`;
}

function readStoredWidth(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

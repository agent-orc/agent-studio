/**
 * Pure label helpers for the studio-shell tab strip. Kept out of
 * studio-shell.component.ts so the component's TypeScript size stays under
 * its baseline budget, same reason as studio-shell.menu-builders.ts.
 */
import { nameWithVisibleText } from '@studio/ui/utils/accessible-name';
import type { TeamTab } from '../../core/navigation/studio-tab';

/** Keep compact tab titles readable by cutting at a word boundary. */
export function truncateTabTitle(title: string, maxCharacters = 38): string {
  const normalized = title.trim().replace(/\s+/g, ' ');
  if (normalized.length <= maxCharacters) return normalized;
  const candidate = normalized.slice(0, Math.max(1, maxCharacters - 1));
  const boundary = candidate.lastIndexOf(' ');
  const visible = boundary >= Math.floor(maxCharacters * 0.55)
    ? candidate.slice(0, boundary)
    : candidate;
  return `${visible.trimEnd()}…`;
}

/** A task key is persisted as `<watchPath>::<jobId>`. During shell restore
 * the tab can render before board data resolves, so its safe fallback must
 * be the user-facing job id rather than the filesystem-bearing key. */
export function taskIdFromKey(taskKey: string): string {
  const separator = taskKey.lastIndexOf('::');
  return separator >= 0 ? taskKey.slice(separator + 2) : taskKey;
}

/** Human-readable fallback used only while document metadata is unavailable. */
export function titleFromDocumentPath(path: string): string {
  const filename = path.split('/').pop() || path;
  const stem = filename.replace(/\.(?:md|html?|json)$/i, '');
  return stem
    .replace(/^\d+[._-]+/, '')
    .replace(/[-_]+/g, ' ')
    .replace(/\b\w/g, character => character.toUpperCase());
}

export interface CompactTabLabelInputs {
  /** The tab's full strip label (`tabLabel`). */
  fullLabel: string;
  /** The leading num chip the strip renders, when there is one (`tabNum`). */
  num: string | null;
  /** Short user-facing id for task-bearing tabs. */
  taskId: string;
}

/**
 * Accessible name of a strip tab: its visible prefix chip and title first
 * (WCAG 2.5.3), then the full label when it says more (AGT-3835).
 */
export function tabAccessibleName(prefix: string | null, title: string, fullLabel: string): string {
  return nameWithVisibleText(prefix ? `${prefix} ${title}` : title, fullLabel);
}

export function teamTabLabel(tab: TeamTab, projects: readonly { id: string; displayName: string }[]): string {
  const id = tab.teamMemberId;
  if (!id) return 'Team';
  if (id === 'departments') return 'Departments';
  if (id === 'magazine') return 'Magazine';
  if (id === 'catalog') return 'Team catalog';
  if (id === 'editor') return 'Workspace team editor';
  if (id === 'evaluation') return 'Workspace team evaluation';
  if (id.startsWith('editor:') || id.startsWith('goals:') || id.startsWith('evaluation:')) {
    const [page, project] = id.split(':', 2);
    const name = projects.find(row => row.id === project)?.displayName ?? project;
    const title = page === 'editor' ? 'Team editor' : page === 'evaluation' ? 'Team evaluation' : 'Goals';
    return `${title} · ${name}`;
  }
  return 'Team member · ' + id;
}

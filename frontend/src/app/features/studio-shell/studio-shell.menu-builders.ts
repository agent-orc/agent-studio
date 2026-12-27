/**
 * Pure helpers that turn the studio-shell's reactive state into MenuItem
 * lists for the shared <app-menu> surface of the project and workspace pickers. Extracted out of studio-shell.component.ts to keep the
 * component's TypeScript size under its baseline budget after F23.
 */
import type { MenuItem } from '@studio/ui/components/menu/index';
import type { RegistryWorkspaceListItem } from '../../models/task.model';
import type { ExplorerProjectNode } from './studio-shell.workspace-groups';

export interface ProjectPickerInputs {
  rows: readonly ExplorerProjectNode[];
  totalProjectJobs: number;
  allProjectsActive: boolean;
  activeTabKind: string | undefined;
  activeProjectId: string | null;
}

export function projectPickerLabel(project: Pick<ExplorerProjectNode, 'displayLabel' | 'shortCode'>): string {
  return project.shortCode ? `${project.displayLabel} (${project.shortCode})` : project.displayLabel;
}

/** Menu row that opens the Workspaces page instead of choosing a scope (AGT-5561). */
export const WORKSPACES_OVERVIEW_ID = '__overview__';

/** The registry workspaces, All workspaces, and last the way to the Workspaces page. */
export function buildWorkspacePickerItems(workspaces: readonly RegistryWorkspaceListItem[], scope: string): readonly MenuItem[] {
  return [
    ...workspaces.map(workspace => ({
      kind: 'row' as const, id: workspace.id, label: workspace.displayName, active: workspace.id === scope,
    })),
    { kind: 'row', id: '__all__', label: 'All workspaces', active: !scope },
    { kind: 'separator' },
    { kind: 'row', id: WORKSPACES_OVERVIEW_ID, label: 'Overview of all workspaces' },
  ];
}

export function buildProjectPickerItems(input: ProjectPickerInputs): readonly MenuItem[] {
  const items: MenuItem[] = [
    {
      kind: 'row',
      id: '__all__',
      label: 'All projects',
      leadingGlyph: { background: 'var(--studio-bg-hover)', initial: '◫' },
      trailingBadge: String(input.totalProjectJobs),
      active: input.allProjectsActive,
    },
  ];
  const projectRows = new Map<string, ExplorerProjectNode>();
  for (const row of input.rows) {
    // A watch path and task rows can use different names for one registered project.
    const key = row.projectId ? `id:${row.projectId}` : `name:${row.name}`;
    const current = projectRows.get(key);
    if (!current || row.totalJobs > current.totalJobs || (row.totalJobs === current.totalJobs && row.isActive)) {
      projectRows.set(key, row);
    }
  }
  for (const p of projectRows.values()) {
    items.push({
      kind: 'row',
      id: p.name,
      label: p.displayLabel,
      hint: p.shortCode ? `(${p.shortCode})` : undefined,
      leadingGlyph: { background: p.color, initial: p.initial },
      trailingBadge: String(p.totalJobs),
      active: (p.isActive || (p.projectId !== null && p.projectId === input.activeProjectId))
        && input.activeTabKind !== 'welcome',
      tooltip: projectPickerLabel(p),
    });
  }
  return items;
}

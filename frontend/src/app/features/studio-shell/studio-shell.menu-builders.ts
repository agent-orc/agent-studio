/**
 * Pure helpers that turn the studio-shell's reactive state into MenuItem
 * lists for the shared <app-menu> surface of the project picker. Extracted out of studio-shell.component.ts to keep the
 * component's TypeScript size under its baseline budget after F23.
 */
import type { MenuItem } from '@studio/ui/components/menu/index';
import type { ExplorerProjectNode } from './components/explorer-workspace-tree/explorer-workspace-groups';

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

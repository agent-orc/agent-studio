/**
 * Pure helpers that turn the studio-shell's reactive state into MenuItem
 * lists for the shared <app-menu> surface of the project picker. Extracted out of studio-shell.component.ts to keep the
 * component's TypeScript size under its baseline budget after F23.
 */
import type { MenuItem } from '@studio/ui/components/menu/index';

export interface ProjectPickerRow {
  name: string;
  initial: string;
  color: string;
  totalJobs: number;
  isActive: boolean;
}

export interface ProjectPickerInputs {
  rows: readonly ProjectPickerRow[];
  totalProjectJobs: number;
  allProjectsActive: boolean;
  activeTabKind: string | undefined;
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
  for (const p of input.rows) {
    items.push({
      kind: 'row',
      id: p.name,
      label: p.name,
      leadingGlyph: { background: p.color, initial: p.initial },
      trailingBadge: String(p.totalJobs),
      active: p.isActive && input.activeTabKind !== 'welcome',
      tooltip: `${p.name} (double-click for Deck)`,
    });
  }
  return items;
}

import type { PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { TASK_DETAIL_SUB_TABS, type TaskDetailSubTab } from '../../../../core/navigation/task-detail-pane';

/** The prompt pane's tabs are the sub-tabs of the Increment 3 panes (AGT-5021). */
export type PromptPaneTabId = TaskDetailSubTab;

/** Type-safe bridge from the generic pane-tabs `tabChange` id. */
export function isPromptPaneTabId(id: string): id is PromptPaneTabId {
  return (TASK_DETAIL_SUB_TABS as readonly string[]).includes(id);
}

/**
 * The tab a task opens on within one pane: an ordinary switch to another task
 * lands on the pane's first tab; a refresh of the same task keeps the tab.
 */
export function nextPromptPaneTabForJobSwitch(
  activeTab: PromptPaneTabId,
  previousJobKey: string | null,
  nextJobKey: string | null,
  firstTab: PromptPaneTabId,
): PromptPaneTabId {
  if (nextJobKey === null || nextJobKey === previousJobKey) return activeTab;
  return previousJobKey !== null ? firstTab : activeTab;
}

const TAB_DEFS: Readonly<Record<PromptPaneTabId, PaneTabDef>> = {
  overview: { id: 'overview', label: 'Overview', icon: 'layout', testid: 'prompt-tab-overview' },
  prompt: { id: 'prompt', label: 'Prompt', icon: 'file', testid: 'prompt-tab-prompt' },
  description: { id: 'description', label: 'Docs', icon: 'folder', testid: 'prompt-tab-description' },
  concept: { id: 'concept', label: 'Concept', icon: 'check', testid: 'prompt-tab-concept' },
  pipeline: { id: 'pipeline', label: 'Pipeline', icon: 'list', testid: 'prompt-tab-pipeline' },
  timeline: { id: 'timeline', label: 'Timeline', icon: 'activity', testid: 'prompt-tab-timeline' },
  evidence: { id: 'evidence', label: 'Evidence', icon: 'check', testid: 'prompt-tab-evidence' },
  'code-review': { id: 'code-review', label: 'Code Review', icon: 'diff', testid: 'prompt-tab-code-review' },
};

/**
 * Tab definitions for the tabs one pane shows, in the given order. Evidence
 * counts its screenshots; Docs counts its documents when there is more than
 * the prompt.
 */
export function buildPromptTabs(tabIds: readonly PromptPaneTabId[], filesCount: number,
  visualEvidenceCount: number): readonly PaneTabDef[] {
  return tabIds.map(id => {
    if (id === 'evidence') return { ...TAB_DEFS.evidence, badge: visualEvidenceCount > 0 ? visualEvidenceCount : null };
    if (id === 'description') return { ...TAB_DEFS.description, badge: filesCount > 1 ? filesCount : null };
    return TAB_DEFS[id];
  });
}

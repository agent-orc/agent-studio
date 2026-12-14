import type { PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';

export type PromptPaneTabId = 'overview' | 'concept' | 'description' | 'timeline' | 'evidence' | 'code-review';

const PROMPT_PANE_TAB_IDS: readonly string[] = ['overview', 'concept', 'description', 'timeline', 'evidence', 'code-review'];

/** Type-safe bridge from the generic pane-tabs `tabChange` id. */
export function isPromptPaneTabId(id: string): id is PromptPaneTabId {
  return PROMPT_PANE_TAB_IDS.includes(id);
}

const CONCEPT_TAB: PaneTabDef = {
  id: 'concept',
  label: 'Concept',
  icon: 'check',
  testid: 'prompt-tab-concept',
};

/**
 * The tab a task opens on. An ordinary switch lands on Overview; a concept card
 * that waits for its concept review opens on its Concept tab (AGT-5018), also on
 * the first task the pane shows.
 */
export function nextPromptPaneTabForJobSwitch(
  activeTab: PromptPaneTabId,
  previousJobKey: string | null,
  nextJobKey: string | null,
  awaitsConceptReview = false,
): PromptPaneTabId {
  if (nextJobKey === null || nextJobKey === previousJobKey) return activeTab;
  if (awaitsConceptReview) return 'concept';
  return previousJobKey !== null ? 'overview' : activeTab;
}

export function buildPromptTabs(filesCount: number, visualEvidenceCount: number,
  concept = false): readonly PaneTabDef[] {
  return [
    {
      id: 'overview',
      label: 'Overview',
      icon: 'layout',
      testid: 'prompt-tab-overview',
    },
    ...(concept ? [CONCEPT_TAB] : []),
    {
      id: 'timeline',
      label: 'Timeline',
      icon: 'activity',
      testid: 'prompt-tab-timeline',
    },
    {
      id: 'evidence',
      label: 'Evidence',
      icon: 'check',
      testid: 'prompt-tab-evidence',
      badge: visualEvidenceCount > 0 ? visualEvidenceCount : null,
    },
    {
      id: 'code-review',
      label: 'Code Review',
      icon: 'diff',
      testid: 'prompt-tab-code-review',
    },
    {
      id: 'description',
      label: 'Docs',
      icon: 'folder',
      testid: 'prompt-tab-description',
      badge: filesCount > 1 ? filesCount : null,
    },
  ];
}


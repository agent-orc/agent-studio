/**
 * The panes of the Increment 3 task detail (AGT-5021), in tab order. Each pane
 * has its own hash route, `#/tasks/<key>/<pane>`; the bare `#/tasks/<key>`
 * opens the pane the card's lane and phase call for.
 */
export const TASK_DETAIL_PANES = ['brief', 'concept', 'runs', 'review', 'changes', 'relations', 'result'] as const;
export type TaskDetailPane = typeof TASK_DETAIL_PANES[number];

/** The tabs inside the panes that group more than one view. */
export const TASK_DETAIL_SUB_TABS = [
  'overview', 'prompt', 'description', 'concept', 'pipeline', 'timeline', 'evidence', 'code-review',
] as const;
export type TaskDetailSubTab = typeof TASK_DETAIL_SUB_TABS[number];

/** A pane and, when the address names one, the tab inside it. */
export interface TaskPaneLocation {
  pane: TaskDetailPane;
  subTab: TaskDetailSubTab | null;
}

export function isTaskDetailPane(value: string | null | undefined): value is TaskDetailPane {
  return value != null && (TASK_DETAIL_PANES as readonly string[]).includes(value);
}

/** The pane that shows a sub-tab, for cross-pane requests such as "open this document". */
export function paneOfSubTab(tab: TaskDetailSubTab): TaskDetailPane {
  switch (tab) {
    case 'overview':
    case 'prompt':
    case 'description':
      return 'brief';
    case 'concept':
      return 'concept';
    case 'pipeline':
    case 'timeline':
      return 'runs';
    case 'evidence':
    case 'code-review':
      return 'review';
  }
}

/** The tabs a pane shows, first tab first; panes without tabs show none. */
export function subTabsOfPane(pane: TaskDetailPane | null): readonly TaskDetailSubTab[] {
  switch (pane) {
    case 'brief': return ['overview', 'prompt', 'description'];
    case 'concept': return ['concept'];
    case 'runs': return ['pipeline', 'timeline'];
    case 'review': return ['evidence', 'code-review'];
    default: return [];
  }
}

/**
 * Old addresses carried `?view=<tab>:<inspector>`: the left pane's tab
 * (overview, concept, timeline, evidence, code-review, description) and the
 * right pane's inspector (task, activity, protocol). A non-default left tab
 * names the pane; on Overview the Task and Activity inspectors do. Overview
 * with the Result inspector, an unknown tab or an unknown inspector opens
 * Brief on its Overview tab.
 */
export function taskPaneForLegacyView(view: string | null): TaskPaneLocation | null {
  if (!view) return null;
  const [tab, inspector] = view.split(':', 2);
  switch (tab) {
    case 'concept':
      return { pane: 'concept', subTab: 'concept' };
    case 'timeline':
      return { pane: 'runs', subTab: 'timeline' };
    case 'evidence':
      return { pane: 'review', subTab: 'evidence' };
    case 'code-review':
      return { pane: 'review', subTab: 'code-review' };
    case 'description':
      return { pane: 'brief', subTab: 'description' };
  }
  if (inspector === 'task') return { pane: 'brief', subTab: 'prompt' };
  if (inspector === 'activity') return { pane: 'runs', subTab: null };
  return { pane: 'brief', subTab: 'overview' };
}

/** Canonical hash path of a task, optionally on one of its panes. */
export function taskPanePath(reference: string, pane: TaskDetailPane | null): string {
  const base = `/tasks/${encodeURIComponent(reference)}`;
  return pane ? `${base}/${pane}` : base;
}

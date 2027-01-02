/** Canonical task routes, shared by the shell, pager and card. */
export const TASK_DETAIL_PANES = [
  'overview', 'brief', 'concept', 'code', 'tests', 'delivery', 'pictures', 'team', 'activity', 'cost', 'related',
] as const;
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

const aliases = new Map<string, TaskDetailPane>([
  ['runs', 'activity'], ['review', 'team'], ['changes', 'code'], ['relations', 'related'], ['result', 'overview'],
]);

export function taskPaneFromPath(value: string): TaskDetailPane | null {
  return isTaskDetailPane(value) ? value : aliases.get(value) ?? null;
}

const sections: Partial<Record<TaskDetailPane, readonly TaskDetailSubTab[]>> = {
  overview: ['overview'],
  brief: ['description', 'prompt'],
  concept: ['concept'],
  activity: ['pipeline', 'timeline'],
  team: ['evidence', 'code-review'],
};

export function subTabsOfPane(pane: TaskDetailPane | null): readonly TaskDetailSubTab[] {
  return pane ? sections[pane] ?? [] : [];
}

export function paneOfSubTab(tab: TaskDetailSubTab): TaskDetailPane {
  return TASK_DETAIL_PANES.find(pane => subTabsOfPane(pane).includes(tab)) ?? 'overview';
}

/** Accept both the old pane names and the original tab:inspector addresses. */
export function taskPaneForLegacyView(view: string | null): TaskPaneLocation | null {
  if (!view) return null;
  const [tab, inspector] = view.split(':', 2);
  if (tab !== 'overview' && (TASK_DETAIL_SUB_TABS as readonly string[]).includes(tab)) {
    const subTab = tab as TaskDetailSubTab;
    return { pane: paneOfSubTab(subTab), subTab };
  }
  const pane = taskPaneFromPath(tab);
  if (pane && (tab !== 'overview' || !inspector)) return { pane, subTab: null };
  if (inspector === 'task') return { pane: 'brief', subTab: 'prompt' };
  if (inspector === 'activity') return { pane: 'activity', subTab: null };
  return { pane: 'overview', subTab: 'overview' };
}

/** Canonical hash path of a task, optionally on one of its panes. */
export function taskPanePath(reference: string, pane: TaskDetailPane | null): string {
  const base = `/tasks/${encodeURIComponent(reference)}`;
  return pane ? `${base}/${pane}` : base;
}

/** Only the Code pane has addresses below its own: `files[/<path>]`, `structure` and `commits` (AGT-5861). */
export function isTaskPaneTail(pane: string, tail: readonly string[]): boolean {
  if (!tail.length) return true;
  return pane === 'code' && (tail[0] === 'files' || ((tail[0] === 'commits' || tail[0] === 'structure') && tail.length === 1));
}

/** What a Code address of this task says after its pane, query included, or an empty text. */
export function codeTailOfTask(route: string, reference: string): string {
  const match = /^\/tasks\/([^/?]+)\/code(\/(?:files(?=[/?]|$)|(?:commits|structure)(?=\?|$)).*)$/.exec(route);
  if (!match) return '';
  let key = match[1];
  try { key = decodeURIComponent(key); } catch { /* keep the raw reference */ }
  return key.toLowerCase() === reference.toLowerCase() ? match[2] : '';
}

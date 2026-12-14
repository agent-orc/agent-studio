import type { PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { TaskState, type TaskDetail, type TaskInfo } from '../../../models/task.model';
import { TASK_DETAIL_PANES, type TaskDetailPane } from '../../../core/navigation/task-detail-pane';
import { awaitsConceptReview, showsConceptTab } from '../components/concept-review.model';

/**
 * The panes a card shows, in tab order (AGT-5021). The Concept pane is the
 * concept review of a concept card with a Dossier (AGT-5018); a concept card
 * changes no code, so it has no Changes pane, as it had no Git pane before.
 */
export function availableTaskPanes(info: TaskInfo): readonly TaskDetailPane[] {
  return TASK_DETAIL_PANES.filter(pane =>
    pane === 'concept' ? showsConceptTab(info) : pane === 'changes' ? info.mode !== 'concept' : true);
}

/**
 * The pane a card opens on when its address names none, following the lane
 * and phase: a concept that waits for its review (in Human review, owner
 * decision E3) opens on Concept, a live run on Runs, a coding card in Human
 * review on Brief, whose Overview holds the acceptance grounds and next steps
 * the decision rests on, an escalated card or one with a result on Result,
 * everything else on Brief.
 */
export function defaultTaskPane(detail: Pick<TaskDetail, 'info' | 'statusMarkdown'>): TaskDetailPane {
  const { info } = detail;
  if (awaitsConceptReview(info) || (showsConceptTab(info) && info.state === TaskState.HumanReview)) return 'concept';
  if (info.state === TaskState.Progress) return 'runs';
  if (info.state === TaskState.HumanReview) return 'brief';
  if (detail.statusMarkdown || info.state === TaskState.Escalated) return 'result';
  return 'brief';
}

/** The requested pane when this card shows it, else the card's default pane. */
export function resolveTaskPane(requested: TaskDetailPane | null,
  detail: Pick<TaskDetail, 'info' | 'statusMarkdown'>): TaskDetailPane {
  return requested && availableTaskPanes(detail.info).includes(requested) ? requested : defaultTaskPane(detail);
}

const PANE_TABS: Readonly<Record<TaskDetailPane, PaneTabDef>> = {
  brief: { id: 'brief', label: 'Brief', icon: 'file', testid: 'task-pane-tab-brief' },
  concept: { id: 'concept', label: 'Concept', icon: 'check', testid: 'task-pane-tab-concept' },
  runs: { id: 'runs', label: 'Runs', icon: 'activity', testid: 'task-pane-tab-runs' },
  review: { id: 'review', label: 'Review', icon: 'eye', testid: 'task-pane-tab-review' },
  changes: { id: 'changes', label: 'Changes', icon: 'diff', testid: 'task-pane-tab-changes' },
  relations: { id: 'relations', label: 'Relations', icon: 'link', testid: 'task-pane-tab-relations' },
  result: { id: 'result', label: 'Result', icon: 'check', testid: 'task-pane-tab-result' },
};

/** Pane tab row: a live dot on Runs while the agent runs, the commit count on Changes. */
export function buildTaskPaneTabs(panes: readonly TaskDetailPane[], state: { running: boolean; commits: number }): PaneTabDef[] {
  return panes.map(pane => {
    if (pane === 'runs' && state.running) return { ...PANE_TABS.runs, indicator: 'live' as const };
    if (pane === 'changes') return { ...PANE_TABS.changes, badge: state.commits > 0 ? state.commits : null };
    return PANE_TABS[pane];
  });
}

import type { PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import type { TaskDetail, TaskInfo } from '../../../models/task.model';
import { TASK_DETAIL_PANES, type TaskDetailPane } from '../../../core/navigation/task-detail-pane';

export function availableTaskPanes(info: TaskInfo): readonly TaskDetailPane[] {
  return TASK_DETAIL_PANES.filter(pane => pane !== 'concept' || info.mode === 'concept');
}

export function resolveTaskPane(requested: TaskDetailPane | null, detail: Pick<TaskDetail, 'info'>): TaskDetailPane {
  return requested && availableTaskPanes(detail.info).includes(requested) ? requested : 'overview';
}

// A partial commit projection cannot establish the size of the whole change.
export function changedFileCount(info: TaskInfo): number | undefined {
  const commits = info.commits?.length ? info.commits : [info.commit].filter(commit => commit != null);
  if (!commits.length || commits.some(commit => !commit.files || commit.files.length !== commit.filesChanged)) {
    return undefined;
  }
  const paths = new Set<string>();
  for (const commit of commits) {
    for (const path of commit.files) paths.add(`${commit.repository ?? ''}\0${path}`);
  }
  return paths.size;
}

type Counts = Partial<Record<'code' | 'tests' | 'pictures' | 'team', number>>;

export function buildTaskPaneTabs(panes: readonly TaskDetailPane[], counts: Counts): PaneTabDef[] {
  return panes.map(id => ({
    id,
    label: id[0].toUpperCase() + id.slice(1),
    testid: 'task-pane-tab-' + id,
    badge: counts[id as keyof Counts] ?? null,
  }));
}

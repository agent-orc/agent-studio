import { Injectable, computed, inject } from '@angular/core';
import type { MarkdownTaskReference } from 'coding-agent-chat/markdown';
import type { TaskInfo } from '../models/task.model';
import { NotificationService } from '@studio/ui/services/notification.service';
import { TaskService } from './task.service';
import { DecisionFocusRequestService, decisionTaskKey } from './decision-focus-request.service';
// These two services are imported from their concrete module paths rather than
// the feature barrels, which is why the cross-feature barrel lint rule is
// disabled on each line below. The studio-shell / task-detail barrels also
// re-export their heavy host components (StudioShellComponent, TaskDetailComponent).
// Those components render <app-markdown-view>, which injects THIS service - so a
// barrel import here closes a module cycle that left the host component def
// undefined at evaluation time (Angular NG0919) and blanked the studio tab strip.
// The barrels share one module per feature, so a service-only import cannot avoid
// pulling the component; the direct path is the narrow break that keeps this
// root-level service out of the component graph.
// eslint-disable-next-line no-restricted-imports
import { TaskSelectionService } from '../features/task-detail/state/task-selection.service';
// eslint-disable-next-line no-restricted-imports
import { StudioTabStateService } from '../features/studio-shell/services/studio-tab-state.service';

export interface TaskOpenOptions {
  /** Put focus on the card's decision area once it renders. */
  readonly focusDecision?: boolean;
}

@Injectable({ providedIn: 'root' })
export class TaskReferenceNavigationService {
  private readonly tasks = inject(TaskService);
  private readonly selection = inject(TaskSelectionService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly notifications = inject(NotificationService);
  private readonly decisionFocus = inject(DecisionFocusRequestService);

  private readonly jobsByTaskKey = computed(() => {
    const map = new Map<string, TaskInfo>();
    for (const job of this.currentJobs()) {
      map.set(taskKeyOf(job), job);
    }
    return map;
  });

  readonly markdownReferences = computed<readonly MarkdownTaskReference[]>(() => {
    const references: MarkdownTaskReference[] = [];
    for (const job of this.currentJobs()) {
      const taskKey = taskKeyOf(job);
      const labels = new Set<string>();
      if (job.key) labels.add(job.key);
      if (job.id) labels.add(job.id);
      const taskKeyTail = taskKey.includes('::')
        ? taskKey.slice(taskKey.lastIndexOf('::') + 2)
        : taskKey;
      if (taskKeyTail) labels.add(taskKeyTail);
      const folderSlug = folderName(job.folderPath);
      if (folderSlug) labels.add(folderSlug);
      for (const label of labels) {
        references.push({ label, taskKey });
      }
    }
    return references;
  }, { equal: sameMarkdownTaskReferences });

  /** `focusDecision` opens the card on its decision area instead of the detail panes (AGT-3833). */
  openTaskKey(taskKey: string | null | undefined, options: TaskOpenOptions = {}): boolean {
    if (!taskKey) return false;
    const job = this.jobsByTaskKey().get(taskKey);
    if (!job) return false;
    if (options.focusDecision) this.decisionFocus.ask(taskKey);
    this.tabs.open({ kind: 'task', taskKey });
    this.selection.openDetail(job);
    return true;
  }

  /**
   * AGT-3872: open a task the board may not have loaded yet, such as a card
   * that was just created, by its storage reference and id.
   */
  openCreatedTask(watchPath: string, jobId: string, options: TaskOpenOptions = {}): void {
    const taskKey = `${watchPath}::${jobId}`;
    if (options.focusDecision) this.decisionFocus.ask(taskKey);
    this.tabs.open({ kind: 'task', taskKey });
    this.selection.openDetailByTaskKey(taskKey);
  }

  /** Open a task by a display reference such as `AGT-1234` (key, id, or folder slug). */
  openReference(label: string | null | undefined, options: TaskOpenOptions = {}): boolean {
    const wanted = (label ?? '').trim().toUpperCase();
    if (!wanted) return false;
    const match = this.markdownReferences().find((item) => item.label.toUpperCase() === wanted);
    return this.openTaskKey(match?.taskKey, options);
  }

  /** {@link openReference}, telling the user when the referenced task is not loaded. */
  openReferenceOrNotify(label: string, options: TaskOpenOptions = {}): boolean {
    if (this.openReference(label, options)) return true;
    this.notifications.info(`${label} is not loaded in the current workspace view.`);
    return false;
  }

  private currentJobs(): readonly TaskInfo[] {
    const source = this.tasks.jobs as unknown;
    if (typeof source === 'function') return source() as readonly TaskInfo[];
    return Array.isArray(source) ? source as readonly TaskInfo[] : [];
  }
}

/**
 * Board cards leave out a task key that equals `{watchPath}::{id}`. TaskService
 * restores it, but one card without it must not break every markdown view.
 */
function taskKeyOf(job: TaskInfo): string {
  return decisionTaskKey(job);
}

function folderName(path: string | null | undefined): string | null {
  const trimmed = (path ?? '').trim().replace(/[\\/]+$/, '');
  if (!trimmed) return null;
  const parts = trimmed.split(/[\\/]+/);
  return parts[parts.length - 1] || null;
}

function sameMarkdownTaskReferences(
  previous: readonly MarkdownTaskReference[],
  current: readonly MarkdownTaskReference[],
): boolean {
  if (previous === current) return true;
  if (previous.length !== current.length) return false;
  return previous.every((reference, index) =>
    reference.label === current[index].label
    && reference.taskKey === current[index].taskKey);
}

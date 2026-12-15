import { Injectable, computed, signal } from '@angular/core';
import {
  paneOfSubTab,
  type TaskDetailPane,
  type TaskDetailSubTab,
} from '../../../core/navigation/task-detail-pane';

/**
 * Owns which pane of the Increment 3 task detail (AGT-5021) shows, and the
 * cross-pane requests that switch it: one pane at a time, chosen from the
 * pane tabs or by a control in another pane (a commit row's review grade, a
 * Result document link, an aspect report).
 *
 * Provided locally on TaskDetailComponent, so each detail instance has its
 * own state.
 */
@Injectable()
export class LayoutPanesService {
  /** The pane the detail shows; set by the task detail from route and lane. */
  readonly activePane = signal<TaskDetailPane>('brief');
  /** The Git resource and polling wait for the Changes pane (AGT-3625). */
  readonly pageGitVisible = signal(false);
  readonly gitVisible = computed(() => this.pageGitVisible() || this.activePane() === 'changes');

  /**
   * A pane another control asks for. The task detail consumes it (clearing it
   * back to `null`), so the switch goes through the same path as a pane tab.
   */
  readonly requestedPane = signal<TaskDetailPane | null>(null);

  /**
   * Cross-pane navigation intent: a tab another pane wants to focus (e.g. the
   * git pane's commit-row code-review rating badge jumping to `code-review`,
   * AGT-1995). The prompt pane of the requested pane consumes it (clearing it
   * back to `null`) once it renders, so the request survives the pane switch.
   */
  readonly requestedPromptTab = signal<TaskDetailSubTab | null>(null);
  readonly requestedPromptAnchor = signal<{ kind?: string; fileName?: string; requestId: number } | null>(null);
  private promptAnchorRequestId = 0;

  /** Show the pane that holds `tab` and ask its prompt pane to focus it. */
  openPromptTab(tab: TaskDetailSubTab, artifactKind?: string, fileName?: string): void {
    if (artifactKind || fileName) {
      this.requestedPromptAnchor.set({ kind: artifactKind, fileName, requestId: ++this.promptAnchorRequestId });
    }
    this.requestedPromptTab.set(tab);
    this.openPane(paneOfSubTab(tab));
  }

  openPane(pane: TaskDetailPane): void {
    this.requestedPane.set(pane);
  }
}

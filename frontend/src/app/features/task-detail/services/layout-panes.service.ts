import { Injectable, computed, signal } from '@angular/core';
import {
  paneOfSubTab,
  type TaskDetailPane,
  type TaskDetailSubTab,
} from '../../../core/navigation/task-detail-pane';

/** Per-card tab selection and cross-tab document, review and pipeline requests. */
@Injectable()
export class LayoutPanesService {
  /** The pane the detail shows; set by the task detail from route and lane. */
  readonly activePane = signal<TaskDetailPane>('overview');
  readonly gitVisible = computed(() => this.activePane() === 'code' || this.activePane() === 'delivery');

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

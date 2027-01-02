import { ChangeDetectionStrategy, Component, computed, effect, inject, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { ResourceName } from '../../../../models/task-core.model';
import { LayoutPanesService } from '../../services/layout-panes.service';
import { TaskSelectionService } from '../../state/task-selection.service';
import { resourceReasonLabel, shownResourceState, type ResourceAnswer } from '../../state/task-resource-states';
import { resourcePhaseTone } from './resource-phase-tone';

const LABELS: Record<ResourceName, { title: string; retry: string }> = {
  overview: { title: 'Overview information unavailable', retry: 'Retry overview' },
  documents: { title: 'Documents unavailable', retry: 'Retry documents' },
  git: { title: 'Git information unavailable', retry: 'Retry Git' },
  usage: { title: 'Usage information unavailable', retry: 'Retry usage' },
  review: { title: 'Review information unavailable', retry: 'Retry review' },
  history: { title: 'History unavailable', retry: 'Retry history' },
};
const ORDER: readonly ResourceName[] = ['overview', 'documents', 'git', 'usage', 'review', 'history'];

/**
 * Independent enrichment state of the selected task inside the rich detail
 * view: one announced line with its own retry per failed, stale or
 * unavailable resource, while the rest of the task stays usable. It also owns
 * the single trigger of the versioned Git resource, which waits for the Git
 * pane (the detail's own `LayoutPanesService`) however that pane opened.
 */
@Component({
  selector: 'app-task-resource-status',
  standalone: true,
  imports: [StatusIndicatorComponent],
  templateUrl: './task-resource-status.component.html',
  styleUrl: './task-resource-status.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TaskResourceStatusComponent {
  private readonly selection = inject(TaskSelectionService);
  private readonly layout = inject(LayoutPanesService);

  readonly problems = computed(() => {
    // A reload keeps the last answered state, so the banner changes only
    // when the server answers a different state.
    const all = this.selection.resourceStates();
    const states = Object.fromEntries(ORDER.map(name => [name, shownResourceState(all[name])])) as
      Record<ResourceName, ResourceAnswer>;
    return ORDER.filter(name => ['warming', 'unavailable', 'error', 'stale'].includes(states[name].phase))
      .map(name => ({ name, ...LABELS[name],
        title: states[name].phase === 'warming' ? `${LABELS[name].title.replace(' unavailable', '')} pending` : LABELS[name].title,
        reason: resourceReasonLabel(states[name].reason),
        tone: resourcePhaseTone(states[name].phase) }));
  });

  constructor() {
    effect(() => {
      if (this.layout.activePane() !== 'cost' || this.selection.resourceStates().usage.phase !== 'idle') return;
      untracked(() => this.selection.loadResource('usage'));
    });
    // Re-requests after a new task or core generation reset Git to idle.
    effect(() => {
      if (!this.layout.gitVisible() || this.selection.resourceStates().git.phase !== 'idle') return;
      untracked(() => this.selection.loadResource('git'));
    });
  }

  retry(name: ResourceName): void {
    this.selection.retryResource(name);
  }
}

import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TaskSkillsData } from '../../../../models/task-core.model';
import type { TaskInfo } from '../../../../models/task.model';
import { TaskService } from '../../../../services/task.service';
import { groupSkillReceipts } from './skill-receipts.model';

/**
 * AGT-5262: the Developer skills each attempt of the card received, read from its
 * immutable receipts. Each skill links to its Skill library detail.
 */
@Component({
  selector: 'app-skill-receipts-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, DatePipe, DecimalPipe, LoadingSurfaceComponent, EmptyStateComponent, StatusIndicatorComponent],
  templateUrl: './skill-receipts-panel.component.html',
  styleUrl: './skill-receipts-panel.component.scss',
})
export class SkillReceiptsPanelComponent {
  private readonly tasks = inject(TaskService);
  readonly task = input.required<TaskInfo>();

  protected readonly data = signal<TaskSkillsData | null>(null);
  protected readonly error = signal(false);
  private readonly reloads = signal(0);
  /** A receipt is written when an attempt starts and when its delivery check ends; both move or touch the lane. */
  private readonly source = computed(() => {
    const task = this.task();
    return { id: task.id, project: task.projectName, state: task.state };
  }, { equal: (a, b) => a.id === b.id && a.project === b.project && a.state === b.state });

  protected readonly attempts = computed(() => {
    const data = this.data();
    return data ? groupSkillReceipts(data.receipts, typeof window === 'undefined' ? '' : window.location.hash) : null;
  });

  constructor() {
    let shownId: string | null = null;
    effect(onCleanup => {
      const { id, project } = this.source();
      this.reloads();
      // Another card clears the panel; a refresh of the same card keeps its rows until the reply.
      if (shownId !== id) this.data.set(null);
      shownId = id;
      this.error.set(false);
      const request = this.tasks.getSkillReceipts(id, project).subscribe({
        next: data => this.data.set(data),
        error: () => this.error.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected reload(): void {
    this.reloads.update(count => count + 1);
  }
}

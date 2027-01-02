import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { CardDelivery } from '../../../../models/card-delivery.model';
import type { TaskReferenceLink } from '../../../../models/task.model';
import { TaskService } from '../../../../services/task.service';
import type { TaskDetailComponent } from '../../task-detail';
import { GitPaneComponent } from '../../components/git-pane/git-pane/git-pane.component';
import { ReleaseGateSectionComponent } from '../../components/release-gate-section/release-gate-section.component';
import { TaskPreviewComponent } from '../../../../components/task-preview/task-preview.component';
import { QuickChangePanelComponent } from '../../components/quick-change-panel/quick-change-panel.component';
import { BatchDetailComponent } from '../../../batch-gate/batch-detail/batch-detail';
import { DeliveryChartComponent } from './delivery-chart/delivery-chart';
import { DeliveryDeploysComponent } from './delivery-deploys/delivery-deploys';
import { DeliveryStepsComponent } from './delivery-steps/delivery-steps';
import { DeliveryStopsComponent } from './delivery-stops/delivery-stops';

/** Where a change is, how it got there and with which deploy it goes live (AGT-5864). */
@Component({
  selector: 'app-task-delivery-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TaskPreviewComponent, QuickChangePanelComponent, BatchDetailComponent, LoadingSurfaceComponent,
    DeliveryStepsComponent, DeliveryChartComponent, DeliveryStopsComponent, DeliveryDeploysComponent,
    GitPaneComponent, ReleaseGateSectionComponent],
  templateUrl: './delivery.html',
  styleUrl: './delivery.scss',
})
export class TaskDeliveryTabComponent {
  private readonly tasks = inject(TaskService);
  readonly card = input.required<TaskDetailComponent>();
  /** Cards that wait on this one: the release gate names them and frees them. */
  readonly dependents = signal<readonly TaskReferenceLink[]>([]);
  private readonly dependentsOf = computed(() => {
    const { id, key, watchPath } = this.card().detail().info;
    return key ? { id, watchPath } : null;
  }, { equal: (a, b) => a?.id === b?.id && a?.watchPath === b?.watchPath });
  private readonly loadDependents = effect(onCleanup => {
    const target = this.dependentsOf();
    this.dependents.set([]);
    if (!target) return;
    const request = this.tasks.getTaskDependents(target.id, 'dependsOn', target.watchPath).subscribe({
      next: links => this.dependents.set(links ?? []),
      error: () => this.dependents.set([]),
    });
    onCleanup(() => request.unsubscribe());
  });

  protected readonly read = signal<{ data: CardDelivery; at: number } | null>(null);
  protected readonly failed = signal(false);
  private readonly reloads = signal(0);
  /** What moves a delivery: its lane, its run, its commit and its integration. */
  private readonly source = computed(() => {
    const { info } = this.card().detail();
    return { id: info.id, project: info.projectName,
      moved: [info.state, info.execution?.status, info.commit?.sha, info.integration?.status].join('|') };
  }, { equal: (a, b) => a.id === b.id && a.project === b.project && a.moved === b.moved });

  constructor() {
    let shownId: string | null = null;
    effect(onCleanup => {
      const { id, project } = this.source();
      this.reloads();
      // A refresh of the same card keeps its panels until the reply.
      if (shownId !== id) this.read.set(null);
      shownId = id;
      this.failed.set(false);
      const request = this.tasks.getCardDelivery(id, project).subscribe({
        next: data => {
          // A reply without a delivery must not take the rest of the tab down with it.
          if (data?.lanes) this.read.set({ data, at: Date.now() });
          else this.failed.set(true);
        },
        error: () => this.failed.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected reload(): void { this.reloads.update(count => count + 1); }
}

import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import type { TaskReferenceLink } from '../../../../models/task.model';
import { TaskService } from '../../../../services/task.service';
import { ReleaseGateSectionComponent } from '../../components/release-gate-section/release-gate-section.component';
import { GitPaneComponent } from '../../components/git-pane/git-pane/git-pane.component';
import { TaskPreviewComponent } from '../../../../components/task-preview/task-preview.component';
import { QuickChangePanelComponent } from '../../components/quick-change-panel/quick-change-panel.component';
import { BatchDetailComponent } from '../../../batch-gate/batch-detail/batch-detail';
import { CardEnvironmentBadgesComponent } from '../../../deployments/components/card-environment-badges/card-environment-badges';

@Component({
  selector: 'app-task-delivery-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [GitPaneComponent, TaskPreviewComponent, QuickChangePanelComponent, BatchDetailComponent, CardEnvironmentBadgesComponent, ReleaseGateSectionComponent],
  templateUrl: './delivery.html',
  styleUrl: './delivery.scss',
})
export class TaskDeliveryTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  private readonly tasks = inject(TaskService);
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
    const read = this.tasks.getTaskDependents(target.id, 'dependsOn', target.watchPath).subscribe({
      next: links => this.dependents.set(links ?? []),
      error: () => this.dependents.set([]),
    });
    onCleanup(() => read.unsubscribe());
  });
}

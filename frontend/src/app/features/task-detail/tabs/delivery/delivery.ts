import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { GitPaneComponent } from '../../components/git-pane/git-pane/git-pane.component';
import { TaskPreviewComponent } from '../../../../components/task-preview/task-preview.component';
import { QuickChangePanelComponent } from '../../components/quick-change-panel/quick-change-panel.component';
import { BatchDetailComponent } from '../../../batch-gate/batch-detail/batch-detail';
import { CardEnvironmentBadgesComponent } from '../../../deployments/components/card-environment-badges/card-environment-badges';

@Component({
  selector: 'app-task-delivery-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [GitPaneComponent, TaskPreviewComponent, QuickChangePanelComponent, BatchDetailComponent, CardEnvironmentBadgesComponent],
  templateUrl: './delivery.html',
  styleUrl: './delivery.scss',
})
export class TaskDeliveryTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { OverviewPaneComponent } from '../../components/prompt-pane/overview-pane/overview-pane.component';

@Component({
  selector: 'app-task-cost-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [OverviewPaneComponent],
  templateUrl: './cost.html',
  styleUrl: './cost.scss',
})
export class TaskCostTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

import { ChangeDetectionStrategy, Component, input, viewChild } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { AgentSettingsComponent } from '../../components/agent-settings/agent-settings.component';
import { OverviewPaneComponent } from '../../components/prompt-pane/overview-pane/overview-pane.component';

@Component({
  selector: 'app-task-cost-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AgentSettingsComponent, OverviewPaneComponent],
  templateUrl: './cost.html',
  styleUrl: './cost.scss',
})
export class TaskCostTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly agent = viewChild.required(AgentSettingsComponent);
}

import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { ProtocolPaneComponent } from '../../components/protocol-pane/protocol-pane/protocol-pane.component';
import { TaskPromptSectionComponent } from '../prompt/prompt';

@Component({
  selector: 'app-task-activity-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ProtocolPaneComponent, TaskPromptSectionComponent],
  templateUrl: './activity.html',
  styleUrl: './activity.scss',
})
export class TaskActivityTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

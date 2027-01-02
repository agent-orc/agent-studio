import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskProtocolSectionComponent } from '../protocol/protocol';
import { TaskPromptSectionComponent } from '../prompt/prompt';

@Component({
  selector: 'app-task-activity-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TaskProtocolSectionComponent, TaskPromptSectionComponent],
  templateUrl: './activity.html',
  styleUrl: './activity.scss',
})
export class TaskActivityTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

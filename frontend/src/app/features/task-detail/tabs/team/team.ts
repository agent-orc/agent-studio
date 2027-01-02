import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskPromptSectionComponent } from '../prompt/prompt';

@Component({
  selector: 'app-task-team-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TaskPromptSectionComponent],
  templateUrl: './team.html',
  styleUrl: './team.scss',
})
export class TaskTeamTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

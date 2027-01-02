import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskPromptSectionComponent } from '../prompt/prompt';

@Component({
  selector: 'app-task-concept-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TaskPromptSectionComponent],
  templateUrl: './concept.html',
  styleUrl: './concept.scss',
})
export class TaskConceptTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

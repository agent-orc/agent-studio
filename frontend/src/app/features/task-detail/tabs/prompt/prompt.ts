import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { PromptPaneComponent } from '../../components/prompt-pane/prompt-pane.component';

@Component({
  selector: 'app-task-prompt-section',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PromptPaneComponent],
  templateUrl: './prompt.html',
  styleUrl: './prompt.scss',
})
export class TaskPromptSectionComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly heading = input.required<string>();
}

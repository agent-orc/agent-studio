import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { GitPaneComponent } from '../../components/git-pane/git-pane/git-pane.component';

@Component({
  selector: 'app-task-code-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [GitPaneComponent],
  templateUrl: './code.html',
  styleUrl: './code.scss',
})
export class TaskCodeTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

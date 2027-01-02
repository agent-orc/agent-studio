import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { CodeBrowserComponent } from '../../components/code-browser/code-browser/code-browser.component';

@Component({
  selector: 'app-task-code-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CodeBrowserComponent],
  templateUrl: './code.html',
  styleUrl: './code.scss',
})
export class TaskCodeTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}

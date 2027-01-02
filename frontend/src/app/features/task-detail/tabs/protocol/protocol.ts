import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { ProtocolPaneComponent } from '../../components/protocol-pane/protocol-pane/protocol-pane.component';

/** The run result (Overview) or the conversation (Activity) of the open card, with one set of bindings. */
@Component({
  selector: 'app-task-protocol-section',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ProtocolPaneComponent],
  templateUrl: './protocol.html',
  styleUrl: './protocol.scss',
})
export class TaskProtocolSectionComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly inspector = input.required<'protocol' | 'activity'>();
}

import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskPicturePairsComponent } from '../../components/protocol-pane/task-picture-pairs/task-picture-pairs.component';
import { ScreenshotStripComponent } from '../../../screenshots/components/screenshot-strip/screenshot-strip.component';
import { CardChatFocusService } from '../../state/card-chat-focus.service';

@Component({
  selector: 'app-task-pictures-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TaskPicturePairsComponent, ScreenshotStripComponent],
  templateUrl: './pictures.html',
  styleUrl: './pictures.scss',
})
export class TaskPicturesTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly focus = inject(CardChatFocusService);
}

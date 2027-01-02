import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { taskPanePath, type TaskDetailPane } from '../../../../core/navigation/task-detail-pane';
import type { TaskInfo } from '../../../../models/task.model';
import { taskUrlKey } from '../../state/task-url';
import type { CardFigureTile } from './card-figures.model';

/** Six figures of the card (AGT-5867). Each tile is a link to the tab that holds the same figure. */
@Component({
  selector: 'app-card-figures',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StudioIconComponent],
  templateUrl: './card-figures.html',
  styleUrl: './card-figures.scss',
})
export class CardFiguresComponent {
  readonly info = input.required<TaskInfo>();
  readonly tiles = input.required<readonly CardFigureTile[]>();
  readonly openPane = output<TaskDetailPane>();

  private readonly key = computed(() => taskUrlKey(this.info()) ?? this.info().id);

  protected href(pane: TaskDetailPane): string {
    return `#${taskPanePath(this.key(), pane)}`;
  }

  /** A plain click stays on the page; with a modifier the browser opens the address. */
  protected open(event: MouseEvent, pane: TaskDetailPane): void {
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    this.openPane.emit(pane);
  }
}

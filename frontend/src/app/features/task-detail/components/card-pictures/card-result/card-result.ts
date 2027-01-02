import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { taskPanePath } from '../../../../../core/navigation/task-detail-pane';
import type { TaskInfo } from '../../../../../models/task.model';
import { taskUrlKey } from '../../../state/task-url';
import { pictureLabel } from '../card-pictures.model';
import type { CardPictures } from '../card-pictures.state';
import { PictureStageComponent } from '../picture-stage/picture-stage';
import { PictureSwitchesComponent } from '../picture-switches/picture-switches';
import { SceneHeadComponent } from '../scene-head/scene-head';

/** What the card delivered, on Overview: its first picture and a short list of what was done (AGT-5869). */
@Component({
  selector: 'app-card-result',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PictureStageComponent, PictureSwitchesComponent, SceneHeadComponent],
  templateUrl: './card-result.html',
  styleUrl: './card-result.scss',
})
export class CardResultComponent {
  readonly info = input.required<TaskInfo>();
  readonly pictures = input.required<CardPictures>();
  /** The short list from the result document. */
  readonly done = input.required<readonly string[]>();
  /** Why there is no picture; null while that is read. */
  readonly emptyReason = input.required<string | null>();
  readonly openGallery = output<void>();
  readonly openResult = output<void>();

  protected readonly count = computed(() => {
    const count = this.pictures().scenes().length;
    return count === 1 ? '1 picture' : `${count} pictures`;
  });
  protected readonly href = computed(() => `#${taskPanePath(taskUrlKey(this.info()) ?? this.info().id, 'pictures')}`);
  protected readonly label = computed(() => {
    const [scene, shown] = [this.pictures().scene(), this.pictures().shown()];
    return scene && shown ? pictureLabel(scene, shown) : '';
  });

  /** A plain click stays on the page; with a modifier the browser opens the address. */
  protected open(event: MouseEvent): void {
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    this.openGallery.emit();
  }
}

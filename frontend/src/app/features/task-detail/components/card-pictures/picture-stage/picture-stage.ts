import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { PictureFrameComponent } from '../../../../screenshots';
import type { CardPicture } from '../card-picture';
import type { PictureSize } from '../card-pictures.model';

/**
 * The large picture of a scene. The host has a height of its own, so nothing moves when the picture
 * arrives or changes; "Actual size" scrolls inside it.
 */
@Component({
  selector: 'app-picture-stage',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PictureFrameComponent],
  templateUrl: './picture-stage.html',
  styleUrl: './picture-stage.scss',
})
export class PictureStageComponent {
  readonly picture = input.required<CardPicture>();
  readonly label = input.required<string>();
  readonly size = input<PictureSize>('fit');

  /** As large as the stage allows, but never larger than the picture is. */
  protected readonly width = computed(() => {
    const { width, height } = this.picture();
    if (!width || !height) return this.size() === 'fit' ? '100cqw' : 'max-content';
    return this.size() === 'fit' ? `min(100cqw, calc(100cqh * ${width / height}), ${width}px)` : `${width}px`;
  });
}

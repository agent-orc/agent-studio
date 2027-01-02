import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import type { CardPictures } from '../card-pictures.state';
import { sceneText } from '../card-pictures.model';

/** Title and description of the shown scene, and the way to the scenes beside it. */
@Component({
  selector: 'app-scene-head',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StudioIconComponent],
  templateUrl: './scene-head.html',
  styleUrl: './scene-head.scss',
})
export class SceneHeadComponent {
  readonly pictures = input.required<CardPictures>();
  /** 2 when the scene names the panel, 3 inside a panel with its own title. */
  readonly level = input<2 | 3>(2);

  protected readonly text = computed(() => {
    const scene = this.pictures().scene();
    return scene ? sceneText(scene) : '';
  });
}

import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { CardPictures } from '../card-pictures.state';
import { pictureSwitches } from '../card-pictures.model';

/** Before or after, desktop or phone, light or dark: the variants of the shown scene. */
@Component({
  selector: 'app-picture-switches',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [SegmentedControlComponent],
  templateUrl: './picture-switches.html',
  styleUrl: './picture-switches.scss',
})
export class PictureSwitchesComponent {
  readonly pictures = input.required<CardPictures>();

  protected readonly switches = computed(() => {
    const [scene, shown] = [this.pictures().scene(), this.pictures().shown()];
    return scene && shown ? pictureSwitches(scene, shown) : [];
  });
}

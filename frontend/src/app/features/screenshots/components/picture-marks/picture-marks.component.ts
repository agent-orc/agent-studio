import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { PictureMark } from '../../models/picture-pairs.model';

/** What each numbered mark on a picture shows, in the order of the numbers. */
@Component({
  selector: 'app-picture-marks',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './picture-marks.component.html',
  styleUrl: './picture-marks.component.scss',
})
export class PictureMarksComponent {
  readonly marks = input.required<readonly PictureMark[]>();
}

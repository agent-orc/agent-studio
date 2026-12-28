import { ChangeDetectionStrategy, Component, input } from '@angular/core';

export interface MobilePicture {
  readonly name: string;
  readonly href: string;
}

/** Result pictures in one row; a tap opens the whole picture. */
@Component({
  selector: 'app-mobile-pictures',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-pictures.html',
  styleUrl: './mobile-pictures.scss',
})
export class MobilePicturesComponent {
  readonly pictures = input.required<readonly MobilePicture[]>();
}

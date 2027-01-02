import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import type { PairedPicture, PictureMark } from '../../models/picture-pairs.model';

/** One picture with the numbered marks on it (AGT-5597). The host gives it its width; the height follows before the picture arrives. */
@Component({
  selector: 'app-picture-frame',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './picture-frame.component.html',
  styleUrl: './picture-frame.component.scss',
})
export class PictureFrameComponent {
  readonly picture = input.required<PairedPicture>();
  /** What the picture shows, for a reader who does not see it. */
  readonly label = input.required<string>();
  readonly marks = input<readonly PictureMark[]>([]);

  private readonly failedUrl = signal<string | null>(null);
  protected readonly failed = computed(() => this.failedUrl() === this.picture().url);

  protected markFailed(): void {
    this.failedUrl.set(this.picture().url);
  }

  /** Keeps a number outside its rectangle, so it hides nothing that changed, but inside the picture. */
  protected numberOffset(percent: number): string {
    return `max(0px, calc(${percent}% - 20px))`;
  }
}

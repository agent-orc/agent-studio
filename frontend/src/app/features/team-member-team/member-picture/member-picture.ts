import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';

/** What stands in the round frame of a member: the picture of the team file, else the monogram. */
@Component({
  selector: 'app-member-picture',
  templateUrl: './member-picture.html',
  styleUrl: './member-picture.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MemberPictureComponent {
  readonly monogram = input.required<string>();
  /** Address of the stored picture; it is only ever shown through `<img>`. */
  readonly url = input<string | null | undefined>(null);

  protected readonly failedUrl = signal<string | null>(null);
  protected readonly shown = computed(() => {
    const url = this.url();
    return url && url !== this.failedUrl() ? url : null;
  });
}

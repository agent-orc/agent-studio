import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject, input, output } from '@angular/core';
import { MOBILE_MENU } from '../mobile-menu';

/**
 * Frame of one phone page: title, one line below it (the `lead` text, or the
 * `[mobileLead]` slot for a line with a status), the content slot, an optional
 * back button and a sticky action area (`[mobileActions]`).
 */
@Component({
  selector: 'app-mobile-page',
  imports: [NgTemplateOutlet],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-page.html',
  styleUrl: './mobile-page.scss',
})
export class MobilePageComponent {
  readonly title = input.required<string>();
  readonly lead = input<string | null>(null);
  /** Shows the back button and the top row of a sub-page. */
  readonly back = input(false);
  /** Short text in the middle of the top row of a sub-page, for example "1 of 6". */
  readonly context = input<string | null>(null);
  readonly backRequest = output<void>();

  protected readonly menu = inject(MOBILE_MENU, { optional: true });
}

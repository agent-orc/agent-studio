import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { MobileHeaderActionsComponent } from '../mobile-header-actions/mobile-header-actions';

/**
 * Frame of one phone page: title, one line below it (the `lead` text, or the
 * `[mobileLead]` slot for a line with a status), the `[mobileTop]` slot above
 * the title for a face or the state of one thing, the content slot, an optional
 * back button and a sticky action area (`[mobileActions]`). A page of the
 * navigation bar also shows the usage of the AI subscriptions.
 */
@Component({
  selector: 'app-mobile-page',
  host: { '[attr.title]': 'null' },
  imports: [MobileHeaderActionsComponent],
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
}

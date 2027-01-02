import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';

/** The way from a waiting item to the page of its card (AGT-5587): a touch target of its own beside the link to the question. */
@Component({
  selector: 'app-mobile-decide-card-link',
  host: { '[attr.title]': 'null' },
  imports: [MobileLinkDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-card-link.html',
  styleUrl: './decide-card-link.scss',
})
export class DecideCardLinkComponent {
  readonly cardKey = input.required<string>();
  readonly title = input.required<string>();
}

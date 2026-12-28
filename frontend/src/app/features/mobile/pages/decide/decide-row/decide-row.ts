import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { DecideListService, cardKeyOf, kindName, type DecideItem } from '../../../../decide';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { DecideCardLinkComponent } from '../decide-card-link/decide-card-link';
import { KIND_ICONS, rowText } from '../models/decide-text';

/** One waiting item as a row of a list: the sign and word of its kind, its title, and what waits for it. */
@Component({
  selector: 'app-mobile-decide-row',
  imports: [DecideCardLinkComponent, MobileLinkDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-row.html',
  host: { class: 'm-row m-open', 'data-testid': 'decide-item' },
})
export class DecideRowComponent {
  readonly item = input.required<DecideItem>();

  protected readonly list = inject(DecideListService);
  protected readonly icon = computed(() => KIND_ICONS[kindName(this.item())]);
  /** The card the item is about; the row then links to its page, too. */
  protected readonly cardKey = computed(() => cardKeyOf(this.item()));
  protected readonly text = computed(() => rowText(this.item(), Date.now()));
}

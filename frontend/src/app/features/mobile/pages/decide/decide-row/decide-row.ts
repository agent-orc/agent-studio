import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { DecideListService, kindName, type DecideItem } from '../../../../decide';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { KIND_ICONS, rowText } from '../models/decide-text';

/** One waiting item as a row of a list: the sign and word of its kind, its title, and what waits for it. */
@Component({
  selector: 'app-mobile-decide-row',
  imports: [MobileLinkDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-row.html',
  host: { class: 'm-row m-open', 'data-testid': 'decide-item' },
})
export class DecideRowComponent {
  readonly item = input.required<DecideItem>();

  protected readonly list = inject(DecideListService);
  protected readonly icon = computed(() => KIND_ICONS[kindName(this.item())]);
  protected readonly text = computed(() => rowText(this.item(), Date.now()));
}

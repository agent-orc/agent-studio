import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { MOBILE_MENU } from '../mobile-menu';
import { MobileUsageComponent } from '../mobile-usage/mobile-usage';

/** The top right of a phone page: the usage of the AI subscriptions on a main page, and "More". */
@Component({
  selector: 'app-mobile-header-actions',
  imports: [MobileUsageComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-header-actions.html',
  host: { class: 'm-end-cell' },
})
export class MobileHeaderActionsComponent {
  readonly usage = input(false);
  protected readonly menu = inject(MOBILE_MENU, { optional: true });
}

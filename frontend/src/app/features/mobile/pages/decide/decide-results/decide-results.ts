import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { DecideListService, countText, type DecideItem } from '../../../../decide';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { DecideRowComponent } from '../decide-row/decide-row';

/** The finished results (`#/m/decide/results`), the longest wait first; those only the Owner may accept stand on their own (AGT-5490). */
@Component({
  selector: 'app-mobile-decide-results',
  imports: [DecideRowComponent, MobilePageComponent, MobileStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-results.html',
  styleUrl: './decide-results.scss',
})
export class DecideResultsComponent {
  protected readonly list = inject(DecideListService);
  private readonly route = inject(MobileRouteService);

  private readonly items = computed(() => [...this.list.of('accept')].sort((a, b) => Date.parse(a.waitingSince) - Date.parse(b.waitingSince)));
  protected readonly sections = computed((): readonly { title: string; items: readonly DecideItem[] }[] => {
    const owner = this.items().filter(item => item.ownerReason);
    const others = this.items().filter(item => !item.ownerReason);
    return [
      { title: 'Finished, only you can accept', items: owner },
      { title: owner.length ? 'Other finished cards' : 'The longest wait first', items: others },
    ].filter(section => section.items.length > 0);
  });
  protected readonly lead = computed(() => this.list.state() !== 'ready' || this.items().length === 0 ? null
    : `${countText(this.items().length, 'card waits', 'cards wait')} for you to accept.`);

  constructor() {
    inject(MobileConnectionService).describe(this.list.pageState);
    void this.list.load();
  }

  protected back(): void {
    this.route.up();
  }
}

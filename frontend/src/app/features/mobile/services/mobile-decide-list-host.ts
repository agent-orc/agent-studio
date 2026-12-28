import { Injectable, inject } from '@angular/core';
import type { DecideAnswer, DecideListHost } from '../../decide';
import { DeviceCopyStore } from './device-copy.store';
import { MobileBadgesService } from './mobile-badges.service';
import { MobileConnectionService } from './mobile-connection.service';
import { MobileScrollService } from './mobile-scroll.service';

/** The phone view around the list of waiting items: the copy on the device, the count on the Decide tab and the scroll area. */
@Injectable()
export class MobileDecideListHost implements DecideListHost {
  private readonly badges = inject(MobileBadgesService);
  private readonly connection = inject(MobileConnectionService);
  private readonly copy = inject(DeviceCopyStore);
  private readonly scroll = inject(MobileScrollService);

  readCopy(): ReturnType<DecideListHost['readCopy']> {
    return this.copy.read<DecideAnswer>('attention');
  }

  writeCopy(answer: DecideAnswer, at: number): Promise<void> {
    return this.copy.write('attention', answer, at);
  }

  removeCopy(): Promise<void> {
    return this.copy.remove('attention');
  }

  replace(update: () => void): void {
    this.scroll.keep(update);
  }

  onReturn(read: () => void): void {
    this.connection.onReturn(read);
  }

  showCount(count: number): void {
    this.badges.set('decide', count);
  }
}

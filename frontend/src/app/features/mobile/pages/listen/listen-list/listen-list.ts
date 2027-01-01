import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileHeaderActionsComponent } from '../../../kit/mobile-header-actions/mobile-header-actions';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { dayTime, episodeLead, episodeSize, episodeTitle, speakerName } from '../../../models/listen';
import { ListenService } from '../../../services/listen.service';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileRouteService } from '../../../services/mobile-route.service';

/** Faces beside an episode. */
const FACES = 3;

/** The episodes of the last days, and when the next one comes. */
@Component({
  selector: 'app-mobile-listen-list',
  imports: [MobileFaceComponent, MobileHeaderActionsComponent, MobileLinkDirective, MobileStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './listen-list.html',
})
export class ListenListComponent {
  protected readonly listen = inject(ListenService);
  protected readonly route = inject(MobileRouteService);

  protected readonly rows = computed(() => (this.listen.list()?.episodes ?? []).map(episode => ({
    id: episode.id, title: episodeTitle(episode), lead: episodeLead(episode),
    meta: `${dayTime(episode.writtenAt, new Date())} · ${episodeSize(episode)}`,
    faces: episode.speakers.slice(0, FACES).map(speaker => ({ role: speaker.role, name: speakerName(speaker) })),
  })));
  /** A list from this device may name a time that is over. */
  protected readonly next = computed(() => {
    const next = this.listen.list()?.next;
    return next && Date.parse(next) > Date.now() ? dayTime(next, new Date()) : null;
  });

  constructor() {
    const connection = inject(MobileConnectionService);
    connection.describe(this.listen.pageState);
    connection.onReturn(() => void this.listen.load());
    void this.listen.load();
  }
}

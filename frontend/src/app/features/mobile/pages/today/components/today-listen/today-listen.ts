import { ChangeDetectionStrategy, Component, computed, effect, inject, input, untracked } from '@angular/core';
import { MobileFaceComponent } from '../../../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../../../kit/mobile-link/mobile-link';
import { episodeSize, episodeTitle, speakerName, type EpisodeSummary } from '../../../../models/listen';
import { ListenPlayerService } from '../../../../services/listen-player.service';
import { ListenService } from '../../../../services/listen.service';
import { MobileRouteService } from '../../../../services/mobile-route.service';

/** "Your update for Sunday" on Today: one tap plays it. */
@Component({
  selector: 'app-today-listen',
  imports: [MobileFaceComponent, MobileLinkDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './today-listen.html',
})
export class TodayListenComponent {
  readonly episode = input.required<EpisodeSummary>();

  private readonly listen = inject(ListenService);
  private readonly player = inject(ListenPlayerService);
  private readonly route = inject(MobileRouteService);

  protected readonly title = computed(() => episodeTitle(this.episode()));
  protected readonly size = computed(() => episodeSize(this.episode()));
  protected readonly faces = computed(() => this.episode().speakers.slice(0, 3).map(speaker => ({ role: speaker.role, name: speakerName(speaker) })));
  protected readonly spoken = computed(() => this.episode().seconds !== null);
  protected readonly playing = computed(() => this.player.phase() === 'playing' && this.player.plays(this.episode().id));

  constructor() {
    // The chapters are read before the tap: a browser plays sound only at once after it.
    effect(() => {
      const { id } = this.episode();
      untracked(() => void this.listen.loadDetail(id).catch(() => undefined));
    });
  }

  /** Play or pause. Without sound, and while a question waits, the page of the episode opens. */
  protected tap(): void {
    const { id } = this.episode();
    const detail = this.listen.detail(id);
    if (this.player.plays(id) && this.player.phase() !== 'question') this.player.toggle();
    else if (this.spoken() && detail && !this.player.plays(id)) this.player.play(detail);
    else this.route.open('listen', [id]);
  }
}

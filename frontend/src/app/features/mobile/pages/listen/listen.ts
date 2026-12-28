import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobileRouteService } from '../../services/mobile-route.service';
import { ListenEpisodeComponent } from './listen-episode/listen-episode';
import { ListenListComponent } from './listen-list/listen-list';

/** The podcast: the episodes (`#/m/listen`) and one episode (`#/m/listen/<id>`). */
@Component({
  selector: 'app-mobile-listen-page',
  imports: [ListenEpisodeComponent, ListenListComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './listen.html',
  styleUrl: './listen.scss',
})
export class MobileListenPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly episode = computed(() => this.route.subPath()[0] ?? null);
}

import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobileHeaderActionsComponent } from '../../kit/mobile-header-actions/mobile-header-actions';
import { MobileLineChartComponent } from '../../kit/mobile-line-chart/mobile-line-chart';
import { MobileMarkComponent } from '../../kit/mobile-mark/mobile-mark';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import { stateWord } from '../../models/project-brief';
import { FULL_PERCENT, backupText, placesText, readingText, serverLines } from '../../models/server-brief';
import { MobileRouteService } from '../../services/mobile-route.service';
import { serversPage } from '../projects/servers-page';

/** One server, `#/m/server/<id>`: why it is fine or needs a look, its load over fourteen days, its cards and its backup. */
@Component({
  selector: 'app-mobile-server-page',
  imports: [MobileHeaderActionsComponent, MobileLineChartComponent, MobileMarkComponent, MobileStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './server.html',
  styleUrl: './server.scss',
})
export class MobileServerPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly page = serversPage();
  protected readonly target = FULL_PERCENT;
  protected readonly view = computed(() => {
    const brief = this.page.brief();
    const server = brief?.servers.find(entry => entry.id === this.route.subPath()[0]);
    if (!server) return null;
    const now = this.page.clock();
    const hidden = (server.running ?? 0) - server.cards.length;
    const more = hidden > 0 && server.cards.length > 0 ? `And ${hidden} more.` : null;
    return {
      server, word: stateWord(server.state), reading: readingText(server, now), backup: backupText(server, now), places: [more, placesText(server)].filter(Boolean).join(' '),
      lines: serverLines(server), noDays: brief?.shortened === 'history',
      cards: server.cards.map(card => ({ ...card, address: `#/tasks/${encodeURIComponent(card.key)}` })),
    };
  });
  /** Only an answer of the server says that it does not know the name. */
  protected readonly missing = computed(() => this.page.brief() ? this.page.unsure() ?? 'unknown' : this.page.stateKind());

  protected back(): void {
    this.route.up();
  }
}

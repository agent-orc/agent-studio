import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ProjectBriefService } from '../../services/project-brief.service';
import { QuickWishComponent } from '../../../quick-wish';
import { CARD_STEPS } from '../../models/card-steps';
import { age } from '../../models/moment';
import { phoneAddress } from '../../models/mobile-entry';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileRouteService } from '../../services/mobile-route.service';
import { ServerBriefService } from '../../services/server-brief.service';
import { DecideListService } from '../../../decide';
import { MobileHeaderActionsComponent } from '../../kit/mobile-header-actions/mobile-header-actions';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import { SERVERS_ROUTE } from '../../models/mobile-route';
import { serversLead } from '../../models/server-brief';
import { MobileNowSheetComponent } from './components/now-sheet/now-sheet';
import type { NowRunningCard } from './models/now.model';
import {
  dayViews, openChangesLine, recoveryLine, reviewLine, surenessLine, technologyRows, technologyTitle, waitingLine, workLine,
} from './models/now-text';
import { MobileNowService } from './services/mobile-now.service';

/**
 * Operations (AGT-5398, AGT-5588), the page `#/m/now` below Today: first the
 * technology, then the work, then the last seven days. The subscriptions are
 * behind the usage button in the header. Quick wishes use the same controls as Deploy.
 */
@Component({
  selector: 'app-mobile-now-page',
  imports: [QuickWishComponent, MobileHeaderActionsComponent, MobileLinkDirective, MobileStateComponent, MobileNowSheetComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './now.html',
  styleUrl: './now.scss',
})
export class MobileNowPageComponent {
  protected readonly projects = inject(ProjectBriefService);
  protected readonly projectNames = computed(() => this.projects.brief()?.projects.map(project => project.name) ?? []);
  private readonly hub = inject(JobsHubClient);
  private ownsHub = false;
  private readonly now = inject(MobileNowService);
  private readonly route = inject(MobileRouteService);
  private readonly servers = inject(ServerBriefService);
  protected readonly serversRoute = SERVERS_ROUTE;

  protected readonly response = this.now.response;
  protected readonly failed = this.now.failed;
  protected readonly fromCopy = this.now.fromCopy;
  private readonly connection = inject(MobileConnectionService);
  protected readonly offline = this.connection.offline;
  protected readonly clock = this.now.clock;
  protected readonly age = computed(() => age(this.now.ageMs()));
  protected readonly problems = computed(() => (this.response()?.health?.problems ?? [])
    .map(problem => ({ ...problem, target: phoneAddress(problem.target) })));

  protected readonly days = computed(() => dayViews(this.response()?.days ?? []));
  private readonly chosenDay = signal<string | null>(null);
  /** The chosen day, today at first. */
  protected readonly shownDay = computed(() => this.days().find(day => day.date === this.chosenDay()) ?? this.days().at(-1) ?? null);

  protected readonly running = computed(() => (this.response()?.running ?? []).map(card => ({
    card, line: workLine(card), done: CARD_STEPS.indexOf(card.step) + 1,
  })));
  protected readonly moreRunning = computed(() => (this.response()?.counts?.running ?? 0) - this.running().length);
  protected readonly segments = [1, 2, 3, 4];

  protected readonly review = computed(() => reviewLine(this.response()?.counts?.inReview ?? null));
  /** Null hides the row: a person without access to the installation has no recoveries to see. */
  protected readonly recovery = computed(() => {
    const response = this.response();
    const recoveries = response?.recoveries ?? null;
    return recoveries === null && !response?.unavailable.includes('recoveries') ? null : recoveryLine(recoveries);
  });

  /** Null hides the section: no project has quick changes, or the answer is older than the figure. Empty means unavailable. */
  protected readonly sureness = computed(() => {
    const response = this.response();
    if (response?.unavailable.includes('quickChanges')) return [];
    if (!response?.quickChanges?.length) return null;
    const clock = new Date(this.clock());
    return response.quickChanges.map(row => ({
      name: `${row.project}, ${row.target}`, sure: surenessLine(row), open: openChangesLine(row, clock, response.timeZone),
    }));
  });

  protected readonly title = computed(() => {
    const response = this.response();
    return response ? technologyTitle(response, this.offline() || this.failed()) : 'Operations';
  });
  /** The state of all servers; null for a person who may not see them. */
  private readonly serversLine = computed((): { readonly tone: StatusTone; readonly text: string } | null => {
    const brief = this.servers.brief();
    if (this.servers.state() === 'absent' || brief?.restricted) return null;
    if (!brief) return { tone: 'neutral', text: this.servers.state() === 'loading' ? 'Loading' : 'Not available right now' };
    const states = brief.servers.map(server => server.state);
    return {
      tone: states.includes('warning') ? 'warning' : states.length === 0 || states.includes('none') ? 'neutral' : 'success',
      text: serversLead(brief.servers) ?? 'No server has reported yet.',
    };
  });
  protected readonly technology = computed(() => {
    const response = this.response();
    return response ? technologyRows(response, new Date(this.clock()), this.serversLine()) : [];
  });
  private readonly decisions = inject(DecideListService);
  protected readonly waiting = computed(() => waitingLine(this.response()?.counts?.waiting ?? null,
    this.decisions.state() === 'ready' ? this.decisions.items().reduce((sum, item) => sum + (item.heldCards ?? 0), 0) : null));

  /** The card of the open sheet; it stays when the card leaves the list meanwhile. */
  protected readonly card = signal<NowRunningCard | null>(null);
  protected readonly sheetOpen = signal(false);

  constructor() {
    this.connection.describe(this.now.pageState);
    this.connection.onReturn(() => this.retry());
    const stops = [this.now.watch(), this.servers.watch(), this.projects.watch()];
    inject(DestroyRef).onDestroy(() => {
      stops.forEach(stop => stop());
      if (this.ownsHub) this.hub.stop();
    });
    effect(() => {
      const key = untracked(this.card)?.key;
      const current = this.response()?.running?.find(card => card.key === key);
      if (current) this.card.set(current);
    });
  }

  protected followChanges(): void {
    if (this.hub.started()) return;
    this.hub.start({});
    this.ownsHub = true;
  }

  protected toggleDay(date: string): void {
    this.chosenDay.update(chosen => chosen === date ? null : date);
  }

  protected openCard(card: NowRunningCard): void {
    this.card.set(card);
    this.sheetOpen.set(true);
  }

  protected back(): void {
    this.route.up();
  }

  protected retry(): void {
    this.now.refresh();
    void this.servers.load();
    void this.projects.load();
  }
}

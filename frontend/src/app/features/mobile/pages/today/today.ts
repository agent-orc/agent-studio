import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AuthService } from '../../../../services/auth.service';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';
import { DecideListService } from '../../../decide';
import { MobileFaceComponent } from '../../kit/mobile-face/mobile-face';
import { MobileHeaderActionsComponent } from '../../kit/mobile-header-actions/mobile-header-actions';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { MobileNotSentComponent } from '../../kit/mobile-not-sent/mobile-not-sent';
import { MobileTalkButtonComponent } from '../../kit/mobile-talk-button/mobile-talk-button';
import { ProjectMissComponent } from '../../kit/project-miss/project-miss';
import { SERVERS_ROUTE, mobileRoutePath } from '../../models/mobile-route';
import type { BriefStageId } from '../../models/brief-stage';
import { latestUpdate } from '../../models/listen';
import { age } from '../../models/moment';
import { chiefOfStaff } from '../../models/talk-topic';
import { missesTarget, stageName, totalText } from '../../models/project-brief';
import { serversTile } from '../../models/server-brief';
import type { MobilePageState } from '../../models/state-line';
import { DecideOutboxService } from '../../services/decide-outbox.service';
import { ListenService } from '../../services/listen.service';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileRouteService } from '../../services/mobile-route.service';
import { ProjectBriefService } from '../../services/project-brief.service';
import { ServerBriefService } from '../../services/server-brief.service';
import { TeamBriefService } from '../../services/team-brief.service';
import { MobileNowService } from '../now/services/mobile-now.service';
import { ReadingListStore } from '../read/state/reading-list.store';
import { TodayBlockComponent } from './components/today-block/today-block';
import { TodayListenComponent } from './components/today-listen/today-listen';
import {
  goalId, greeting, headline, joinedState, leadText, operationsLine, otherDecisions, shownNeeds, todayChanges, todayGoals, todayNeeds,
  type TodayFacts, type TodayNeed,
} from './models/today-text';
import { todayTopic } from './models/today-topic';
import { TodayVisitService } from './services/today-visit.service';

/** The stages the tiles lead to; Learn stands on the Projects page. */
const TILES: readonly BriefStageId[] = ['build', 'release', 'run', 'use'];

/**
 * The start page of the phone view (AGT-5588): does anything need me today,
 * what has changed, how do my goals stand, and how do the projects do (AGT-5590). Every block has its own source,
 * so one that fails says so and the others stay.
 */
@Component({
  selector: 'app-mobile-today-page',
  imports: [
    MobileFaceComponent, MobileHeaderActionsComponent, MobileLinkDirective, MobileNotSentComponent, MobileTalkButtonComponent, ProjectMissComponent,
    StatusIndicatorComponent, TodayBlockComponent, TodayListenComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './today.html',
  styleUrl: './today.scss',
})
export class MobileTodayPageComponent {
  protected readonly list = inject(DecideListService);
  protected readonly team = inject(TeamBriefService);
  protected readonly now = inject(MobileNowService);
  protected readonly projects = inject(ProjectBriefService);
  protected readonly servers = inject(ServerBriefService);
  protected readonly documents = inject(ReadingListStore);
  private readonly listen = inject(ListenService);
  protected readonly outbox = inject(DecideOutboxService);
  protected readonly visit = inject(TodayVisitService);
  private readonly auth = inject(AuthService);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly route = inject(MobileRouteService);
  private readonly connection = inject(MobileConnectionService);

  protected readonly offline = this.connection.offline;
  protected readonly serversRoute = SERVERS_ROUTE;
  /** Moves with every refresh of Operations, so the ages on the page move, too. */
  private readonly clock = computed(() => new Date(this.now.clock()));
  protected readonly greeting = computed(() => greeting(this.clock(), this.auth.status()?.user?.displayName ?? null));

  protected readonly needs = computed(() => {
    const facts = this.team.brief()?.team ?? null;
    return todayNeeds(this.list.items(), facts && this.readOnly() ? { ...facts, canRenew: false } : facts, this.clock());
  });
  protected readonly shown = computed(() => shownNeeds(this.needs()));
  protected readonly others = computed(() => otherDecisions(this.list.items().length, this.needs()));

  /** The update to listen to; without one Today has no block for it. */
  protected readonly update = computed(() => latestUpdate(this.listen.list(), this.now.clock()));

  private readonly facts = computed<TodayFacts>(() => {
    const sources = [this.list, this.team].map(source => ({ missing: source.state() !== 'ready', loading: source.state() === 'loading' }));
    sources.push({ missing: !this.now.response(), loading: !this.now.response() && !this.now.failed() });
    return {
      needs: this.needs().length, now: this.now.response(),
      loading: sources.some(source => source.loading),
      incomplete: sources.some(source => source.missing) || this.list.unread() > 0,
      stale: this.offline() || [this.list, this.team, this.now].some(source => source.pageState().failed),
    };
  });
  protected readonly headline = computed(() => headline(this.facts()));
  protected readonly lead = computed(() => leadText(this.facts(), this.visit.before(), this.now.pageState().at, this.clock()));

  private readonly changeStates = computed(() => [
    { name: 'The state of the Studio', loaded: !!this.now.response(), state: this.now.pageState() },
    { name: 'The results of the team', loaded: !!this.team.brief(), state: this.team.pageState() },
    // A person who may not read documents misses none.
    ...(this.documents.state() === 'denied' ? []
      : [{ name: 'The new documents', loaded: this.documents.state() === 'ready', state: this.documents.pageState() }]),
  ]);
  protected readonly changes = computed(() => {
    const before = this.visit.before();
    if (!before) return [];
    return todayChanges({ now: this.now.response(), team: this.team.brief(), documents: this.documents.items() }, before);
  });
  /** The sources of the changes that could not be read now. */
  protected readonly changesFailed = computed(() => this.changeStates().filter(source => source.state.failed).map(source => source.name));
  protected readonly changesLoading = computed(() => this.visit.before() === undefined
    || this.changeStates().some(({ loaded, state }) => !state.failed && (!loaded || state.fromCopy)));

  protected readonly goals = computed(() => {
    const brief = this.team.brief();
    return brief ? todayGoals(brief) : null;
  });
  /** Four numbers over all projects. */
  protected readonly tiles = computed(() => {
    const brief = this.projects.brief();
    return brief && TILES.map(id => ({ id, name: stageName(id), total: totalText(brief, id) }));
  });
  /** The servers have their own source; a person who may not see them gets an empty list and no tile. */
  protected readonly serversTile = computed(() => {
    const state = this.servers.state();
    const brief = this.servers.brief();
    if (brief) return serversTile(brief.servers);
    return state === 'loading' || state === 'absent' ? null : { value: null, text: 'Not available right now' };
  });
  protected readonly miss = computed(() => this.projects.brief()?.projects.find(missesTarget) ?? null);
  protected readonly operations = computed(() => {
    const response = this.now.response();
    return response ? operationsLine(response, this.offline() || this.now.failed()) : null;
  });

  /** What a conversation from here is about: the page as it stands now. */
  protected readonly topic = computed(() => {
    const person = chiefOfStaff(this.team.brief());
    return person && todayTopic(person, {
      headline: this.headline(), lead: this.lead(), needs: this.needs(), others: this.others(), changes: this.changes(), goals: this.goals()?.rows ?? [],
      operations: this.operations(), stale: this.facts().stale || this.facts().incomplete,
    });
  });

  constructor() {
    this.connection.describe(computed(() => joinedState([this.list, this.team, this.now, this.documents, this.projects, this.servers, this.listen].map(source => source.pageState()))));
    this.connection.onReturn(() => this.load());
    const stops = [this.now.watch(), this.projects.watch(), this.servers.watch()];
    void this.list.load();
    void this.team.load();
    void this.listen.load();
    this.documents.refresh(false);
    void this.visit.open();
    const onVisible = () => { if (document.visibilityState === 'visible') void this.visit.open(); };
    document.addEventListener('visibilitychange', onVisible);
    inject(DestroyRef).onDestroy(() => {
      stops.forEach(stop => stop());
      document.removeEventListener('visibilitychange', onVisible);
    });
    this.noteVisit();
  }

  protected load(): void {
    this.now.refresh();
    void this.team.load();
    void this.listen.load();
    this.documents.refresh(false);
    void this.projects.load();
    void this.servers.load();
  }

  /** How old an answer is that could not be refreshed; without a connection the line at the top says it for the whole page. */
  protected oldAge(state: MobilePageState): string | null {
    return state.failed && state.at !== null && !this.offline() ? age(Math.max(0, this.now.clock() - state.at)) : null;
  }

  protected href(need: TodayNeed): string {
    return '#' + mobileRoutePath(need.link);
  }

  /** A tap and "Decide now" walk through everything that needs the person, not through the whole list. */
  protected openNeed(event: MouseEvent, need: TodayNeed): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.list.walk.set(this.needs().flatMap(entry => entry.occurrenceId ?? []));
    this.route.open(need.link.page, need.link.subPath);
  }

  /** Remember what the person sees now for the next visit; an answer from this device is nothing new. */
  private noteVisit(): void {
    const fresh = (state: MobilePageState) => state.at !== null && !state.fromCopy && !state.failed;
    effect(() => {
      const state = this.now.pageState();
      const day = this.now.response()?.days?.at(-1);
      if (this.visit.before() === undefined || !fresh(state)) return;
      untracked(() => this.visit.note('now', day ? { day: { at: state.at!, date: day.date, finished: day.finished } } : {}));
    });
    effect(() => {
      const brief = this.team.brief();
      if (this.visit.before() === undefined || !brief || !fresh(this.team.pageState())) return;
      untracked(() => this.visit.note('team', { steps: Object.fromEntries(brief.goals.map(goal => [goalId(goal), goal.stepsDone ?? 0])) }));
    });
    effect(() => {
      if (this.visit.before() === undefined || !fresh(this.documents.pageState())) return;
      untracked(() => this.visit.note('documents'));
    });
  }
}

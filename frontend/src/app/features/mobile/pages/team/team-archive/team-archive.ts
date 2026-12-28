import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { TEAM_GOALS_TAB } from '../../../models/mobile-route';
import { archivedText, goalState, type TeamArchivedGoal } from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService, readFailure } from '../../../services/team-brief.service';

/** The goals that ended, newest first (AGT-5558): title, result, who answered for it and the date. */
@Component({
  selector: 'app-mobile-team-archive',
  imports: [MobileLinkDirective, MobilePageComponent, MobileStateComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-archive.html',
  styleUrl: './team-archive.scss',
})
export class TeamArchiveComponent {
  private readonly team = inject(TeamBriefService);
  private readonly route = inject(MobileRouteService);
  protected readonly state = signal<'loading' | 'ready' | 'error' | 'offline'>('loading');
  private readonly goals = signal<readonly TeamArchivedGoal[]>([]);
  protected readonly rows = computed(() => this.goals().map(goal => ({
    goal, state: goalState(goal, false), text: archivedText(goal, new Date()), path: ['goal', goal.project, goal.key],
  })));

  constructor() {
    void this.load();
  }

  protected back(): void {
    this.route.up([TEAM_GOALS_TAB]);
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    try {
      this.goals.set(await this.team.archive());
      this.state.set('ready');
    } catch (error: unknown) {
      const failure = readFailure(error);
      // A server without the archive answers 404.
      this.state.set(failure === 'gone' ? 'error' : failure);
    }
  }
}

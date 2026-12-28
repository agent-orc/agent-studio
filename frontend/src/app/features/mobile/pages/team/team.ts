import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { TEAM_GOALS_TAB } from '../../models/mobile-route';
import { MobileRouteService } from '../../services/mobile-route.service';
import { TeamArchiveComponent } from './team-archive/team-archive';
import { TeamGoalComponent } from './team-goal/team-goal';
import { TeamListComponent, type TeamTab } from './team-list/team-list';
import { TeamMemberComponent } from './team-member/team-member';

/** The Team page: the people (`#/m/team`), the goals (`…/goals`), the ended goals (`…/archive`), one goal (`…/goal/<project>/<key>`) and one member (`…/member/<instance>`). */
@Component({
  selector: 'app-mobile-team-page',
  imports: [TeamArchiveComponent, TeamListComponent, TeamGoalComponent, TeamMemberComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team.html',
  styleUrl: './team.scss',
})
export class MobileTeamPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly tab = computed<TeamTab>(() => this.route.subPath()[0] === TEAM_GOALS_TAB ? 'goals' : 'people');
  protected readonly goal = computed(() => {
    const [kind, project, key] = this.route.subPath();
    return kind === 'goal' && project && key ? { project, key } : null;
  });
  protected readonly archive = computed(() => this.route.subPath()[0] === 'archive');
  protected readonly member = computed(() => {
    const [kind, id] = this.route.subPath();
    return kind === 'member' && id ? id : null;
  });
}

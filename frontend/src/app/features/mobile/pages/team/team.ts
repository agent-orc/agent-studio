import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobileRouteService } from '../../services/mobile-route.service';
import { TeamGoalComponent } from './team-goal/team-goal';
import { TeamListComponent } from './team-list/team-list';
import { TeamMemberComponent } from './team-member/team-member';

/** The Team page: the team (`#/m/team`), one goal (`…/goal/<project>/<key>`) and one member (`…/member/<instance>`). */
@Component({
  selector: 'app-mobile-team-page',
  imports: [TeamListComponent, TeamGoalComponent, TeamMemberComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team.html',
  styleUrl: './team.scss',
})
export class MobileTeamPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly goal = computed(() => {
    const [kind, project, key] = this.route.subPath();
    return kind === 'goal' && project && key ? { project, key } : null;
  });
  protected readonly member = computed(() => {
    const [kind, id] = this.route.subPath();
    return kind === 'member' && id ? id : null;
  });
}

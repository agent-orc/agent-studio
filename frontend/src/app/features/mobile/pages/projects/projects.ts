import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { isBriefStage } from '../../models/brief-stage';
import { SERVERS_ROUTE } from '../../models/mobile-route';
import { MobileRouteService } from '../../services/mobile-route.service';
import { ProjectsListComponent } from './projects-list/projects-list';
import { ProjectsStageComponent } from './projects-stage/projects-stage';
import { ServersListComponent } from './servers-list/servers-list';

/** The Projects page: all projects (`#/m/projects`), one stage over all of them (`…/<stage>`), and all servers (`…/servers`). */
@Component({
  selector: 'app-mobile-projects-page',
  imports: [ProjectsListComponent, ProjectsStageComponent, ServersListComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './projects.html',
  styleUrl: './projects.scss',
})
export class MobileProjectsPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly servers = computed(() => this.route.subPath()[0] === SERVERS_ROUTE.subPath[0]);
  protected readonly stage = computed(() => {
    const [stage] = this.route.subPath();
    return isBriefStage(stage) ? stage : null;
  });
}

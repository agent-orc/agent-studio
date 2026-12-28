import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { isBriefStage } from '../../models/brief-stage';
import { MobileRouteService } from '../../services/mobile-route.service';
import { ProjectsListComponent } from './projects-list/projects-list';
import { ProjectsStageComponent } from './projects-stage/projects-stage';

/** The Projects page: all projects (`#/m/projects`) and one stage over all of them (`…/<stage>`). */
@Component({
  selector: 'app-mobile-projects-page',
  imports: [ProjectsListComponent, ProjectsStageComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './projects.html',
  styleUrl: './projects.scss',
})
export class MobileProjectsPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly stage = computed(() => {
    const [stage] = this.route.subPath();
    return isBriefStage(stage) ? stage : null;
  });
}

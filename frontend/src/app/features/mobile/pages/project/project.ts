import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobileHeaderActionsComponent } from '../../kit/mobile-header-actions/mobile-header-actions';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import { isBriefStage } from '../../models/brief-stage';
import { MobileRouteService } from '../../services/mobile-route.service';
import { ProjectBriefService } from '../../services/project-brief.service';
import { projectsPage } from '../projects/projects-page';
import { ProjectOverviewComponent } from './project-overview/project-overview';
import { ProjectStageComponent } from './project-stage/project-stage';

/** One project, `#/m/project/<id>`, and one stage of it, `…/<stage>`. */
@Component({
  selector: 'app-mobile-project-page',
  imports: [MobileHeaderActionsComponent, MobileStateComponent, ProjectOverviewComponent, ProjectStageComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project.html',
  styleUrl: './project.scss',
})
export class MobileProjectPageComponent {
  protected readonly projects = inject(ProjectBriefService);
  private readonly route = inject(MobileRouteService);
  protected readonly page = projectsPage();
  protected readonly project = computed(() => this.projects.brief()?.projects.find(project => project.id === this.route.subPath()[0]) ?? null);
  protected readonly stage = computed(() => {
    const stage = this.route.subPath()[1];
    return isBriefStage(stage) ? stage : null;
  });
  /** A copy may be older than the project, so only an answer of the server says that it does not exist. */
  protected readonly missing = computed(() => {
    const { fromCopy, failed } = this.projects.pageState();
    if (!this.projects.brief()) return this.page.stateKind();
    return !fromCopy ? 'unknown' : failed ? this.page.failedKind() : 'loading';
  });

  protected back(): void {
    this.route.up();
  }
}

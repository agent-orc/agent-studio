import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileLoopComponent } from '../../../kit/mobile-loop/mobile-loop';
import { MobileLoopTrackComponent } from '../../../kit/mobile-loop-track/mobile-loop-track';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { ProjectMissComponent } from '../../../kit/project-miss/project-miss';
import { BRIEF_STAGES } from '../../../models/brief-stage';
import {
  byWorkspace, lookText, loopOf, missesTarget, projectsLead, shortenedText, stageName, totalText, valueText, type ProjectLoop,
} from '../../../models/project-brief';
import { ProjectBriefService } from '../../../services/project-brief.service';
import { projectsPage } from '../projects-page';
import { ProjectsSegmentsComponent } from '../projects-segments/projects-segments';

/** Projects shown as a card above the list; the list names all of them. */
const MAX_MISSES = 2;
/** One of each sign, for the explanation. */
const EXAMPLE: ProjectLoop = { stages: ['ok', 'ok', 'warning', 'none', 'none'], verdict: 'yes' };

/** All projects and whether each one is successful, `#/m/projects`. */
@Component({
  selector: 'app-projects-list',
  imports: [
    MobileLinkDirective, MobileLoopComponent, MobileLoopTrackComponent, MobilePageComponent, MobileSheetComponent, MobileStateComponent,
    ProjectMissComponent, ProjectsSegmentsComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './projects-list.html',
  styleUrl: './projects-list.scss',
})
export class ProjectsListComponent {
  protected readonly projects = inject(ProjectBriefService);
  protected readonly page = projectsPage();
  protected readonly signsOpen = signal(false);
  protected readonly example = EXAMPLE;
  protected readonly stageNames = BRIEF_STAGES.map(stageName);

  protected readonly lead = computed(() => projectsLead(this.projects.brief()?.projects ?? []));
  protected readonly misses = computed(() => (this.projects.brief()?.projects ?? []).filter(missesTarget).slice(0, MAX_MISSES));
  protected readonly totals = computed(() => {
    const brief = this.projects.brief();
    return brief && BRIEF_STAGES.map(id => ({ id, name: stageName(id), total: totalText(brief, id) }));
  });
  protected readonly shortened = computed(() => {
    const brief = this.projects.brief();
    return brief && shortenedText(brief);
  });
  protected readonly groups = computed(() => {
    const brief = this.projects.brief();
    return (brief ? byWorkspace(brief) : []).map(group => ({
      id: group.id, name: group.name, rows: group.projects.map(project => ({
        id: project.id, name: project.name, loop: loopOf(project), look: lookText(project),
        measure: project.success && { name: project.success.name, value: valueText(project.success.value, project.success.unit) },
      })),
    }));
  });
}

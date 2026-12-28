import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileMarkComponent } from '../../../kit/mobile-mark/mobile-mark';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import type { BriefStageId } from '../../../models/brief-stage';
import {
  byUrgency, leadNumber, shortenedText, stageName, stageOf, stageQuestion, stateWord, totalText, valueText,
} from '../../../models/project-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { ProjectBriefService } from '../../../services/project-brief.service';
import { projectsPage } from '../projects-page';

/** One stage over all projects, `#/m/projects/<stage>`: its question, the total, and the projects that need a look first. */
@Component({
  selector: 'app-projects-stage',
  imports: [MobileLinkDirective, MobileMarkComponent, MobilePageComponent, MobileStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './projects-stage.html',
  styleUrl: './projects-stage.scss',
})
export class ProjectsStageComponent {
  readonly stage = input.required<BriefStageId>();

  protected readonly projects = inject(ProjectBriefService);
  private readonly route = inject(MobileRouteService);
  protected readonly page = projectsPage();
  protected readonly name = computed(() => stageName(this.stage()));
  protected readonly question = computed(() => stageQuestion(this.stage()));
  protected readonly view = computed(() => {
    const brief = this.projects.brief();
    const id = this.stage();
    return brief && {
      total: totalText(brief, id), shortened: shortenedText(brief),
      rows: byUrgency(brief.projects, id).map(project => {
        const { state } = stageOf(project, id);
        const number = leadNumber(project, id);
        return { id: project.id, name: project.name, state, text: [stateWord(state), number?.name].filter(Boolean).join(' · '),
          value: number && valueText(number.value, number.unit) };
      }),
    };
  });

  protected back(): void {
    this.route.up();
  }
}

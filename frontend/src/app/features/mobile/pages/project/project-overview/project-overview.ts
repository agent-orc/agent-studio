import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { lineShape } from '../../../kit/mobile-line-chart/line-geometry';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileLoopComponent } from '../../../kit/mobile-loop/mobile-loop';
import { MobileLoopTrackComponent } from '../../../kit/mobile-loop-track/mobile-loop-track';
import { MobileMarkComponent } from '../../../kit/mobile-mark/mobile-mark';
import { BRIEF_STAGES } from '../../../models/brief-stage';
import {
  leadNumber, lookText, loopOf, shortenedText, stageName, stageOf, stateWord, valueText, type BriefProject,
} from '../../../models/project-brief';
import { ProjectBriefService } from '../../../services/project-brief.service';
import { ProjectGoalsComponent } from '../project-goals/project-goals';
import { ProjectMeasureComponent } from '../project-measure/project-measure';

/** Is the project successful, how do its five stages stand, and what is its goal. */
@Component({
  selector: 'app-project-overview',
  imports: [MobileLinkDirective, MobileLoopComponent, MobileLoopTrackComponent, MobileMarkComponent, ProjectGoalsComponent, ProjectMeasureComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-overview.html',
  host: { class: 'm-parts' },
})
export class ProjectOverviewComponent {
  readonly project = input.required<BriefProject>();
  readonly age = input<string | null>(null);

  private readonly projects = inject(ProjectBriefService);
  protected readonly loop = computed(() => loopOf(this.project()));
  protected readonly look = computed(() => lookText(this.project()));
  protected readonly shortened = computed(() => {
    const brief = this.projects.brief();
    return brief && shortenedText(brief);
  });
  protected readonly rows = computed(() => BRIEF_STAGES.map(id => {
    const { state } = stageOf(this.project(), id);
    const number = leadNumber(this.project(), id);
    return {
      id, name: stageName(id), state, text: [stateWord(state), number?.name].filter(Boolean).join(' · '),
      line: number?.series ? lineShape(number.series)?.path ?? null : null, value: number && valueText(number.value, number.unit),
    };
  }));
}

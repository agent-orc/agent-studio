import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { BRIEF_STAGES, type BriefStageId } from '../../../models/brief-stage';
import {
  emptyStageText, nextStage, shortenedText, stageName, stageOf, stageQuestion, stateWord, type BriefProject,
} from '../../../models/project-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { ProjectBriefService } from '../../../services/project-brief.service';
import { ProjectNumberComponent } from '../project-number/project-number';

/** One stage of a project: every number with its line, target and sentence, and the way to the next stage. */
@Component({
  selector: 'app-project-stage',
  imports: [ProjectNumberComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-stage.html',
  host: { class: 'm-parts' },
})
export class ProjectStageComponent {
  readonly project = input.required<BriefProject>();
  readonly stage = input.required<BriefStageId>();
  readonly age = input<string | null>(null);

  private readonly projects = inject(ProjectBriefService);
  private readonly route = inject(MobileRouteService);
  protected readonly tabs = computed(() => BRIEF_STAGES.map(id => {
    const { state } = stageOf(this.project(), id);
    return { id, name: stageName(id), state, label: `${stageName(id)}: ${stateWord(state).toLowerCase()}` };
  }));
  protected readonly question = computed(() => stageQuestion(this.stage()));
  protected readonly numbers = computed(() => stageOf(this.project(), this.stage()).numbers);
  protected readonly empty = computed(() => emptyStageText(this.project(), this.stage()));
  protected readonly measured = computed(() => stageOf(this.project(), this.stage()).state !== 'none');
  protected readonly shortened = computed(() => {
    const brief = this.projects.brief();
    return brief && shortenedText(brief);
  });
  protected readonly next = computed(() => {
    const id = nextStage(this.stage());
    return { id, question: stageQuestion(id) };
  });

  /** The stages take each other's place, so Back leads to where the first one was opened. */
  protected show(stage: BriefStageId): void {
    this.route.replace('project', [this.project().id, stage]);
  }
}

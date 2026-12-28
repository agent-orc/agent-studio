import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { BRIEF_STAGES } from '../../models/brief-stage';
import { stageName, type ProjectLoop } from '../../models/project-brief';
import { LoopViewService } from '../../services/loop-view.service';

/**
 * The stages of a project as a line with their names, for a person who chose it
 * instead of the ring. `app-mobile-loop` beside it carries the text for screen readers.
 */
@Component({
  selector: 'app-mobile-loop-track',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-loop-track.html',
})
export class MobileLoopTrackComponent {
  readonly loop = input.required<ProjectLoop>();
  protected readonly shown = computed(() => this.view() === 'line');
  protected readonly stages = computed(() => BRIEF_STAGES.map((id, index) => ({ id, name: stageName(id), state: this.loop().stages[index] })));
  private readonly view = inject(LoopViewService).view;
}

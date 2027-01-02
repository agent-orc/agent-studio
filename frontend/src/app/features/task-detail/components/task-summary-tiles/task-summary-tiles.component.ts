import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TaskDetailPane } from '../../../../core/navigation/task-detail-pane';
import type { TaskInfo } from '../../../../models/task.model';
import type { TaskPipelineResponse } from '../../../task-pipeline';
import type { ProtocolVerdict } from '../protocol-pane/protocol-verdict';
import { buildSummaryTiles } from './task-summary-tiles.model';

/**
 * The four summary tiles of the Increment 3 task detail (AGT-5021). Each tile
 * opens the pane that holds its facts in full.
 */
@Component({
  selector: 'app-task-summary-tiles',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NgTemplateOutlet, StatusIndicatorComponent],
  templateUrl: './task-summary-tiles.component.html',
  styleUrl: './task-summary-tiles.component.scss',
})
export class TaskSummaryTilesComponent {
  readonly info = input.required<TaskInfo>();
  readonly outcome = input.required<ProtocolVerdict>();
  readonly running = input(false);
  readonly elapsed = input('');
  readonly commits = input(0);
  /** The card's pipeline and its current execution, as the detail polls it. */
  readonly pipeline = input<TaskPipelineResponse | null>(null);
  /** The open tab: a tile that leads there is text, not a link to itself. */
  readonly openTab = input<TaskDetailPane>('overview');
  readonly openPipeline = output<void>();
  readonly openPane = output<TaskDetailPane>();

  readonly firstStepCount = 5;

  readonly tiles = computed(() => {
    const response = this.pipeline();
    // A reply without its catalogue (an older server, a stub) names no steps.
    const catalogue = response?.pipeline;
    const steps = catalogue?.allSteps
      ?? [...(catalogue?.pre ?? []), ...(catalogue?.core ?? []), ...(catalogue?.post ?? [])];
    return buildSummaryTiles({
      info: this.info(),
      outcome: this.outcome(),
      running: this.running(),
      elapsed: this.elapsed(),
      execution: response?.execution ?? null,
      stepNames: new Map(steps.map(step => [step.id, step.displayName])),
      commits: this.commits(),
    });
  });
}

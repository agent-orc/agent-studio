import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { TechnicalDetailsComponent } from '../../../../components/technical-details/technical-details';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { laneName } from '../../../../models/lane-presentation';
import { parkedBlockerLabel } from '../../../../models/parked-blocker-presentation';
import { laneAge } from '../../../../models/work-lanes';
import { taskCardNow } from '../task-card/task-card-clock';

/**
 * Increment 3 compact card facts (AGT-5020): how long the card has been in its
 * lane (`part="age"`, card head) and, on an Escalated card, why it escalated
 * (`part="reason"`, under the title).
 */
@Component({
  selector: 'app-task-card-lane-facts',
  imports: [StatusIndicatorComponent, TechnicalDetailsComponent, TooltipDirective],
  templateUrl: './task-card-lane-facts.html',
  styleUrl: './task-card-lane-facts.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TaskCardLaneFactsComponent {
  readonly job = input.required<TaskInfo>();
  readonly part = input.required<'age' | 'reason'>();

  protected readonly age = computed(() => laneAge(this.job(), taskCardNow()));
  protected readonly ageTooltip = computed(() => `Time in ${laneName(this.job().state)}`);
  protected readonly reason = computed(() => {
    const job = this.job();
    const blocker = job.parkedBlocker;
    const stored = blocker?.reason?.trim();
    if (job.state !== TaskState.Escalated || !blocker || !stored) return null;
    return { kind: parkedBlockerLabel(blocker.blockerType || 'escalated'), text: job.plainReason ?? stored, stored };
  });
}

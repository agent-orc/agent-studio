import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, Injector, computed, inject, input } from '@angular/core';
import { TechnicalDetailsComponent } from '../technical-details/technical-details';
import { TaskState, type TaskInfo } from '../../models/task.model';
import { TaskReferenceNavigationService } from '../../services/task-reference-navigation.service';
import { NowTickService } from '../../services/now-tick.service';
import { effectivePickupHold } from '../pickup-hold/effective-pickup-hold';

@Component({
  selector: 'app-card-waiting-line',
  standalone: true,
  imports: [AppTooltipDirective, TechnicalDetailsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './card-waiting-line.html',
  styleUrl: './card-waiting-line.scss',
})
export class CardWaitingLineComponent {
  readonly task = input.required<TaskInfo>();
  readonly detail = input(false);
  private readonly injector = inject(Injector);
  private readonly now = inject(NowTickService).now;
  readonly reason = computed(() => {
    const task = this.task();
    const queue = task.liveStatus?.queue;
    if (task.state === TaskState.AutoReview && queue?.kind === 'review'
      && queue.state === 'integration' && queue.reasonCode === 'integration-conflict-hold') {
      return queue.reason ?? task.waitingReason;
    }
    return task.state === TaskState.Ready ? task.plainReason ?? task.waitingReason : task.waitingReason;
  });
  /**
   * AGT-4223: a dispatch-plan reason is current only while the hold it was
   * serialized from is. effectivePickupHold owns that lifetime; once it drops
   * the expired plan the line says it awaits refresh instead of restating it.
   */
  readonly dispatchPlanExpired = computed(() => {
    const hold = this.task().pickupHold;
    return hold?.mechanism === 'dispatch-plan'
      && effectivePickupHold(this.task(), [], this.now()) !== hold;
  });
  /** The board hides the hold block while a reason is shown, so the line keeps its position. */
  readonly dispatchPosition = computed(() => {
    const task = this.task();
    return task.state === '2-ready' && task.waitingReason && task.pickupHold?.mechanism === 'dispatch-plan'
      && !this.dispatchPlanExpired() ? task.dispatchPlanPosition ?? null : null;
  });
  readonly dependencyKeys = computed(() => this.task().waitingReason
    ? (this.task().waitsOn?.items ?? []).filter(item => !item.fulfilled).map(item => item.key) : []);

  open(key: string, event: Event): void {
    event.preventDefault();
    event.stopPropagation();
    this.injector.get(TaskReferenceNavigationService).openReferenceOrNotify(key);
  }
}

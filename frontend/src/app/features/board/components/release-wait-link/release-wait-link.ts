import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { PendingReleaseNavigationService } from '../../../../services/pending-release-navigation.service';

/** AGT-5389: a Ready card names each card whose release it waits for and leads to that item in Needs you. */
@Component({
  selector: 'app-release-wait-link',
  imports: [AppTooltipDirective],
  templateUrl: './release-wait-link.html',
  styleUrl: './release-wait-link.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ReleaseWaitLinkComponent {
  private readonly navigation = inject(PendingReleaseNavigationService);
  readonly task = input.required<TaskInfo>();
  protected readonly keys = computed<readonly string[]>(() => {
    const { state, waitsOn } = this.task();
    if (state !== TaskState.Ready || !waitsOn) return [];
    return waitsOn.releaseTargetKeys ?? (waitsOn.items ?? []).filter(item => item.waitingForRelease).map(item => item.key);
  });

  /** The card itself opens on click, so the link keeps the event. */
  protected open(event: Event, key: string): void {
    event.preventDefault();
    event.stopPropagation();
    this.navigation.open(key);
  }
}

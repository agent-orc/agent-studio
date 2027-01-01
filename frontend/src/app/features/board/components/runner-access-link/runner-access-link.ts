import { ChangeDetectionStrategy, Component, Injector, computed, inject, input } from '@angular/core';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { isOwnerRemedy } from '../../../../models/remedy-action.model';
import { AuthSessionState } from '../../../../services/auth.service';
import { RemedyNavigationService } from '../../../../services/remedy-navigation.service';

/** AGT-5675: a Ready card no assigned runner may take leads the Owner to the page that allows its project. */
@Component({
  selector: 'app-runner-access-link',
  imports: [AppTooltipDirective],
  templateUrl: './runner-access-link.html',
  styleUrl: './runner-access-link.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunnerAccessLinkComponent {
  private readonly injector = inject(Injector);
  private readonly session = inject(AuthSessionState);
  readonly task = input.required<TaskInfo>();
  protected readonly resolution = computed(() => {
    const { state, pickupHold } = this.task();
    if (state !== TaskState.Ready || !this.session.owner()) return null;
    return pickupHold?.resolutions?.find(resolution => isOwnerRemedy(resolution.action)) ?? null;
  });

  /** The card itself opens on click, so the link keeps the event. */
  protected open(event: Event): void {
    event.preventDefault();
    event.stopPropagation();
    this.injector.get(RemedyNavigationService).open(this.resolution()?.action);
  }
}

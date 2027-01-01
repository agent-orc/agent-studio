import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { DatePipe } from '@angular/common';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { HostCodingPause } from '../../../../models/task.model';
import { hostCodingPauseIsOver, hostCodingPauseLabel } from '../../models/host-coding-pause';
import type { HostActionKind } from '../../models/remote-host.model';

/** AGT-5478: why a host gets no new coding work, until when, which cards failed, and the way to end it early. */
@Component({
  selector: 'app-host-coding-pause', standalone: true,
  imports: [AppTooltipDirective, DatePipe, StatusIndicatorComponent],
  templateUrl: './host-coding-pause.html', styleUrl: './host-coding-pause.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class HostCodingPauseComponent {
  readonly pause = input.required<HostCodingPause>();
  readonly now = input.required<number>();
  readonly busy = input<HostActionKind | null>(null);
  readonly resumed = output<void>();
  readonly label = computed(() => hostCodingPauseLabel(this.pause(), this.now()));
  readonly over = computed(() => hostCodingPauseIsOver(this.pause(), this.now()));
}

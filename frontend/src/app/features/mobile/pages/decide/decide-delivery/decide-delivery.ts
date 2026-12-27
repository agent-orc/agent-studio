import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { DecideCheck, DecideFile } from '../../../models/decide-question';

/** What a finished card delivered: review and tests, and its result pictures. */
@Component({
  selector: 'app-mobile-decide-delivery',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-delivery.html',
  styleUrl: './decide-delivery.scss',
})
export class DecideDeliveryComponent {
  readonly checks = input.required<readonly DecideCheck[]>();
  readonly pictures = input.required<readonly DecideFile[]>();
}

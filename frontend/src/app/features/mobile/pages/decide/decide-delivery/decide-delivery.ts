import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MobilePicturesComponent } from '../../../kit/mobile-pictures/mobile-pictures';
import type { DecideCheck, DecideFile } from '../../../../decide';

/** What a finished card delivered: review and tests, and its result pictures. */
@Component({
  selector: 'app-mobile-decide-delivery',
  imports: [MobilePicturesComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-delivery.html',
  styleUrl: './decide-delivery.scss',
})
export class DecideDeliveryComponent {
  readonly checks = input.required<readonly DecideCheck[]>();
  readonly pictures = input.required<readonly DecideFile[]>();
}

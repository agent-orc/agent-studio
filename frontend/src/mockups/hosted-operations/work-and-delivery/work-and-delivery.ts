import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { HostedOperationsReview } from '../review-state';

@Component({
  selector: 'mockup-work-and-delivery',
  standalone: true,
  templateUrl: './work-and-delivery.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkAndDeliveryComponent {
  readonly review = inject(HostedOperationsReview);
}

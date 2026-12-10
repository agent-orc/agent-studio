import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { HostedOperationsReview } from '../review-state';

@Component({
  selector: 'mockup-runtime-resources',
  standalone: true,
  imports: [DecimalPipe],
  templateUrl: './runtime-resources.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RuntimeResourcesComponent {
  readonly review = inject(HostedOperationsReview);
}

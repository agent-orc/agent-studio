import { ChangeDetectionStrategy, Component, ViewEncapsulation, HostListener, type OnInit, inject, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { RuntimeOperationsComponent } from './runtime-operations/runtime-operations';
import { WorkAndDeliveryComponent } from './work-and-delivery/work-and-delivery';
import { HostedOperationsReview } from './review-state';

@Component({
  selector: 'mockup-hosted-operations',
  standalone: true,
  imports: [StatusIndicatorComponent, RuntimeOperationsComponent, WorkAndDeliveryComponent],
  providers: [HostedOperationsReview],
  templateUrl: './hosted-operations.html',
  styleUrl: './hosted-operations.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.None,
})
export class HostedOperationsComponent implements OnInit {
  readonly embedded = input(false);
  readonly review = inject(HostedOperationsReview);

  ngOnInit(): void {
    this.syncRoute();
  }

  @HostListener('window:hashchange')
  syncRoute(): void {
    this.review.syncRoute(this.embedded());
  }
}

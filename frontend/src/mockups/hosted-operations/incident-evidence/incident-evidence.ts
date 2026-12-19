import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { HostedOperationsReview } from '../review-state';

@Component({
  selector: 'mockup-incident-evidence',
  standalone: true,
  imports: [StatusIndicatorComponent],
  templateUrl: './incident-evidence.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class IncidentEvidenceComponent {
  readonly review = inject(HostedOperationsReview);
}

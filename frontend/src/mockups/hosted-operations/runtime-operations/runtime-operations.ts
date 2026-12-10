import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { DecimalPipe } from '@angular/common';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { IncidentEvidenceComponent } from '../incident-evidence/incident-evidence';
import { RuntimeResourcesComponent } from '../runtime-resources/runtime-resources';
import { HostedOperationsReview } from '../review-state';

@Component({
  selector: 'mockup-runtime-operations',
  standalone: true,
  imports: [DecimalPipe, StatusIndicatorComponent, IncidentEvidenceComponent, RuntimeResourcesComponent],
  templateUrl: './runtime-operations.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RuntimeOperationsComponent {
  readonly review = inject(HostedOperationsReview);
}

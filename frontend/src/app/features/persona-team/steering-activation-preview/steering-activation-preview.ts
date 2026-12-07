import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { SteeringActivationPreview } from '../persona-team-view/persona-team.model';

@Component({
  selector: 'app-steering-activation-preview',
  standalone: true,
  imports: [DatePipe, DecimalPipe],
  templateUrl: './steering-activation-preview.html',
  styleUrl: './steering-activation-preview.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SteeringActivationPreviewComponent {
  readonly preview = input.required<SteeringActivationPreview>();
  readonly evidenceLabels: Readonly<Record<string, string>> = {
    'gate-stage-receipts': 'Gate stage receipts',
    'verification-receipts': 'Verification receipts',
    'fleet-operator-cases': 'Fleet operator cases',
    'reliability-reports': 'Reliability reports',
  };
}

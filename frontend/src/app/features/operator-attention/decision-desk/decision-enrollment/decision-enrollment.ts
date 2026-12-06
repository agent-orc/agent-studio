import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { enrollmentMemory, formatAccessTime, HOST_PURPOSE_LABELS, type RunnerEnrollmentRequest } from '../../../access';

@Component({
  selector: 'app-decision-enrollment',
  standalone: true,
  host: { 'data-testid': 'decision-enrollment-request' },
  templateUrl: './decision-enrollment.html',
  styleUrl: './decision-enrollment.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionEnrollmentComponent {
  readonly request = input.required<RunnerEnrollmentRequest>();
  readonly reason = input.required<string>();
  readonly actionLabel = input.required<string>();
  readonly review = output<void>();

  protected readonly enrollmentMemory = enrollmentMemory;
  protected readonly enrollmentTime = formatAccessTime;
  protected readonly enrollmentPurpose = HOST_PURPOSE_LABELS;
}

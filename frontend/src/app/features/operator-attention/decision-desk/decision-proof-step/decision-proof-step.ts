import { ChangeDetectionStrategy, Component, input } from '@angular/core';

@Component({
  selector: 'app-decision-proof-step',
  templateUrl: './decision-proof-step.html',
  styleUrl: './decision-proof-step.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionProofStepComponent {
  readonly sha = input.required<string>();
  readonly route = input.required<string>();
}

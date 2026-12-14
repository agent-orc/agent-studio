import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TeamFlow } from '../decision-record';

/** AGT-4982: right, team version and each step of a team decision on the decision detail page. */
@Component({
  selector: 'app-team-decision-flow',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './team-decision-flow.component.html',
  styleUrl: './team-decision-flow.component.scss',
})
export class TeamDecisionFlowComponent {
  readonly flow = input.required<TeamFlow>();
}

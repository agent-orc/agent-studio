import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TeamDecisionEntry } from '../../../decision-records/decision-record';

@Component({
  selector: 'app-team-decision-list',
  imports: [StatusIndicatorComponent],
  templateUrl: './team-decision-list.html',
  styleUrl: './team-decision-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamDecisionListComponent {
  readonly title = input.required<string>();
  readonly entries = input.required<readonly TeamDecisionEntry[]>();
  readonly failed = input(false);
}

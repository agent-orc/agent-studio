import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { teamMemberReasonLabel } from '../team-member-reasons';
import type { TeamMemberReport } from '../team-member-team-view/team-member-team.model';

@Component({
  selector: 'app-team-member-report-content',
  standalone: true,
  imports: [DecimalPipe, StatusIndicatorComponent],
  templateUrl: './team-member-report-content.html',
  styleUrl: './team-member-report-content.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberReportContentComponent {
  readonly report = input.required<TeamMemberReport>();
  protected readonly reasonLabel = teamMemberReasonLabel;
}

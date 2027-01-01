import { DatePipe, TitleCasePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui';
import { EnvironmentProposalPathsComponent } from '../environment-proposal-paths/environment-proposal-paths';
import { teamMemberItemStateTone, type TeamMemberItem } from '../team-member-team-view/team-member-team.model';

@Component({
  selector: 'app-team-member-charter-summary',
  standalone: true,
  imports: [DatePipe, TitleCasePipe, EnvironmentProposalPathsComponent, StatusIndicatorComponent],
  templateUrl: './team-member-charter-summary.html',
  styleUrl: './team-member-charter-summary.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberCharterSummaryComponent {
  readonly teamMemberItemStateTone = teamMemberItemStateTone;
  readonly platform = input(false);
  readonly charter = input.required<string>();
  readonly proposals = input.required<readonly TeamMemberItem[]>();
  readonly duties = computed(() => this.charter().split(/(?<=\.)\s+/));
  readonly recentChanges = computed(() => this.proposals().filter(item => item.environmentPaths?.length)
    .sort((a, b) => b.createdAtUtc.localeCompare(a.createdAtUtc)).slice(0, 5));
}

import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { FirstLoadComponent } from '../../../../components/first-load/first-load';
import type { FirstLoadRead } from '../../../../utils/first-load';
import { MemberPresentationApprovalComponent } from '../../../member-presentation';
import type { TeamDecisionEntry } from '../../../decision-records/decision-record';

@Component({
  selector: 'app-team-decision-list',
  host: { '[attr.title]': 'null' },
  imports: [FirstLoadComponent, MemberPresentationApprovalComponent, StatusIndicatorComponent],
  templateUrl: './team-decision-list.html',
  styleUrl: './team-decision-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamDecisionListComponent {
  readonly title = input.required<string>();
  readonly entries = input.required<readonly TeamDecisionEntry[]>();
  readonly read = input.required<FirstLoadRead>();
  /** A decision of the list was closed here. */
  readonly decided = output<void>();

  protected readonly labels: Record<TeamDecisionEntry['kind'], string> = {
    'team-change': 'Team change', 'team-hire-approval': 'Hiring approval', 'revert-proposal': 'Revert proposal',
    'team-chat-proposal': 'Member proposal', 'design-review-grounds': 'Design decision',
  };

  /** AGT-4980: a revert proposal stays pinned until its addressee decides it. */
  protected pinnedLabel(entry: TeamDecisionEntry): string {
    if (entry.kind === 'team-change') return 'Pinned';
    if (entry.kind === 'revert-proposal') return entry.addresseeKind === 'team-member' ? 'Waits for the team top' : 'Owner decision needed';
    return 'Owner decision needed';
  }
}

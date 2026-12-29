import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { roleFieldName } from '../team-member-role-update/team-member-role-update.model';
import type { TeamMemberHistoryEvent } from '../team-member-team-view/team-member-team.model';

const ACTIONS: Partial<Record<string, string>> = {
  activate: 'Activated', adopt: 'Adopted by the Owner', attributes: 'Settings changed', pause: 'Paused', resume: 'Resumed',
  deactivate: 'Deactivated', retire: 'Retired',
};

/** The revisions a member ran, with the changed fields of a revision it took over by itself (AGT-5654). */
@Component({ selector: 'app-team-member-role-history', standalone: true, imports: [DatePipe],
  templateUrl: './team-member-role-history.html', styleUrl: './team-member-role-history.scss',
  changeDetection: ChangeDetectionStrategy.OnPush })
export class TeamMemberRoleHistoryComponent {
  readonly history = input<readonly TeamMemberHistoryEvent[]>([]);
  readonly newestFirst = computed(() => [...this.history()].reverse());
  readonly actionName = (action: string) => ACTIONS[action]
    ?? action.charAt(0).toUpperCase() + action.slice(1).replace(/-/g, ' ');
  readonly names = (fields: readonly string[]) => fields.map(roleFieldName).join(', ');
}

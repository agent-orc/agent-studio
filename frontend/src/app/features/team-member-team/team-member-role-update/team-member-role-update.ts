import { ChangeDetectionStrategy, Component, computed, inject, input, LOCALE_ID } from '@angular/core';
import { TeamMemberRoleHistoryComponent } from '../team-member-role-history/team-member-role-history';
import type { TeamMemberHistoryEvent } from '../team-member-team-view/team-member-team.model';
import { roleFieldSentences, type TeamMemberRoleField } from './team-member-role-update.model';

/** AGT-5654: what a newer Agent role revision asks of the Owner, the projected "Adopt revision" and the revisions so far. */
@Component({ selector: 'app-team-member-role-update', standalone: true, imports: [TeamMemberRoleHistoryComponent],
  templateUrl: './team-member-role-update.html', styleUrl: './team-member-role-update.scss',
  changeDetection: ChangeDetectionStrategy.OnPush })
export class TeamMemberRoleUpdateComponent {
  /** The revision the Owner can adopt; null when there is none. */
  readonly revision = input<string | null>(null);
  readonly fields = input<readonly TeamMemberRoleField[] | null>();
  readonly history = input<readonly TeamMemberHistoryEvent[]>([]);
  private readonly locale = inject(LOCALE_ID);
  readonly sentences = computed(() => this.revision()
    ? (this.fields() ?? []).flatMap(field => roleFieldSentences(field, this.locale)) : []);
}

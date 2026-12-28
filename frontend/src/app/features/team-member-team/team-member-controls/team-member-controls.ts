import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output, type TemplateRef } from '@angular/core';
import type { TeamMemberEntry } from '../team-member-team-view/team-member-team.model';
import { TeamMemberRunLineComponent } from '../team-member-run-line/team-member-run-line';

/** The Owner's controls in the header of a team member page, with the state of the latest run below them. */
@Component({ selector: 'app-team-member-controls', standalone: true, imports: [NgTemplateOutlet, TeamMemberRunLineComponent],
  templateUrl: './team-member-controls.html', styleUrl: './team-member-controls.scss',
  changeDetection: ChangeDetectionStrategy.OnPush })
export class TeamMemberControlsComponent {
  readonly person = input.required<TeamMemberEntry>();
  readonly workspaceId = input.required<string>();
  readonly busy = input(false);
  /** Why the last of these actions failed; empty without a failure. */
  readonly error = input('');
  /** The Owner's identity check, shown before a reactivation. */
  readonly verification = input.required<TemplateRef<unknown>>();
  readonly asked = output<void>();
  readonly changed = output<'resume' | 'activate' | 'pause' | 'deactivate'>();
  readonly retired = output<void>();
  readonly runRequested = output<void>();
  readonly runFailed = output<unknown>();

  /** A deactivated member has nothing to run, pause or deactivate. */
  readonly inactive = computed(() => this.person().activation?.state === 'inactive');

  /** The Steering role only runs on cases; a retired member is read-only and a deactivated one is off. */
  readonly canRunNow = computed(() => (this.person().id !== 'steering' || this.person().source !== 'catalogue')
    && this.person().activation?.state !== 'retired' && !this.inactive());
  readonly reactivatable = computed(() => {
    const member = this.person().activation;
    return this.inactive() && member?.place?.kind === 'project' && member.roleId !== 'steering';
  });
}

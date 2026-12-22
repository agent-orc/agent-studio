import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { GoalView } from '../../../models/project-goals.model';
import { goalTeamPresentation } from '../goal-page.model';

/**
 * U6 of the goal page (AGT-5290): the human owner, the team, the team-lead
 * role and instance (AGT-5286) and the mode (AGT-5291; missing means shadow)
 * with the cadence. Without a running team-lead instance, mode and cadence
 * read "not running".
 */
@Component({
  selector: 'app-goal-team',
  templateUrl: './goal-team.html',
  styleUrl: './goal-team.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalTeamComponent {
  readonly goal = input.required<GoalView>();
  readonly team = computed(() => goalTeamPresentation(this.goal()));
}

import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { goalCardText } from '../../../models/goal-text';
import { goalSince, goalState, limitText, responsibleOf, stepBar, stepsText, type TeamBrief } from '../../../models/team-brief';

/** The tab Goals: will the goals be reached, who answers for them, and the limits they keep to. */
@Component({
  selector: 'app-mobile-team-goals',
  imports: [MobileFaceComponent, MobileLinkDirective, MobileStateComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-goals.html',
  styleUrl: './team-goals.scss',
})
export class TeamGoalsComponent {
  readonly brief = input.required<TeamBrief>();

  private readonly rows = computed(() => {
    const { goals, team } = this.brief();
    return goals.map(goal => ({ goal, state: goalState(goal, team.canRenew), path: ['goal', goal.project, goal.key] }));
  });
  protected readonly goals = computed(() => {
    const now = new Date();
    return this.rows().filter(({ goal }) => goal.kind === 'goal').map(row => ({
      ...row, since: goalSince(row.goal, now), text: goalCardText(row.goal, this.brief().team.canRenew), steps: stepBar(row.goal),
      progress: stepsText(row.goal), lead: row.goal.responsible ? responsibleOf(row.goal.responsible) : null,
    }));
  });
  protected readonly limits = computed(() => this.rows().filter(({ goal }) => goal.kind === 'limit')
    .map(row => ({ ...row, text: limitText(row.goal, this.brief().team.canRenew) })));
}

import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { DecideListService, type DecideItem } from '../../../../decide';
import { waitingItem } from '../../../models/goal-text';
import type { TeamGoal } from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';

/** What a goal waits for, with the way to the question. The phone view has already read the list of open decisions. */
@Component({
  selector: 'app-mobile-team-goal-question',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-goal-question.html',
  styleUrl: './team-goal-question.scss',
})
export class TeamGoalQuestionComponent {
  readonly goal = input.required<TeamGoal>();
  readonly owner = input.required<boolean>();

  private readonly list = inject(DecideListService);
  private readonly route = inject(MobileRouteService);
  protected readonly item = computed(() => waitingItem(this.goal(), this.list.items()));
  /** Why there is no button. */
  protected readonly note = computed(() => {
    if (!this.owner()) return null;
    switch (this.list.state()) {
      case 'ready': return 'This question is not on the page Decide.';
      case 'loading': return 'The question is loading.';
      default: return 'The open decisions could not be loaded.';
    }
  });

  protected decide(item: DecideItem): void {
    // Only this question; the answer leads back to the goal.
    this.list.walk.set([item.occurrenceId]);
    this.route.open('decide', [item.occurrenceId]);
  }
}

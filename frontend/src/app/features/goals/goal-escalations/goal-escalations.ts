import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { GoalDecision } from '../../../models/project-goals.model';
import { HARD_LIMIT_ALTERNATIVE, hardLimitEscalations } from '../goal-decisions.model';

/**
 * Open owner escalations of hard-limit conflicts (AGT-5289, review of AGT-4768,
 * owner decision E12): each with its question, the recommended option and the
 * way to the Decision Desk, which answers it. Shown first in U4 of the goal
 * page and on the Goals page selection panel.
 */
@Component({
  selector: 'app-goal-escalations',
  imports: [DatePipe, StatusIndicatorComponent],
  templateUrl: './goal-escalations.html',
  styleUrl: './goal-escalations.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalEscalationsComponent {
  readonly decisions = input.required<readonly GoalDecision[]>();
  /** The goal page names the empty case; the Goals page panel shows nothing without an escalation. */
  readonly showEmpty = input(false);
  readonly headingId = input('goal-escalations-title');

  readonly escalations = computed(() => hardLimitEscalations(this.decisions()));
  readonly alternative = HARD_LIMIT_ALTERNATIVE;
}

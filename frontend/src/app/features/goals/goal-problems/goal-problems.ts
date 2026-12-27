import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { goalHref } from '../../../core/navigation/studio-route';
import { taskPanePath } from '../../../core/navigation/task-detail-pane';
import { withRouteSegment } from '../../../core/navigation/url-hash.util';
import { teamMemberLabel } from '../../../domain/goals/goal-labels';
import type { GoalDecision, GoalProblem } from '../../../models/project-goals.model';
import { NowTickService } from '../../../services/now-tick.service';
import { elapsedLabel } from '../goal-cards.model';
import { deciderLabel, decisionStatePresentation, otherDecisions, problemPresentation, problemTarget } from '../goal-decisions.model';
import { GoalEscalationsComponent } from '../goal-escalations/goal-escalations';

/**
 * U4 of the goal page (AGT-5289): open hard-limit escalations first, then the
 * goal's problems with since-when and who is on it (AGT-5283), then the other
 * open decisions and the recent ones (AGT-5276). Answering stays in the
 * Decision Desk; every decision links there.
 */
@Component({
  selector: 'app-goal-problems',
  imports: [DatePipe, GoalEscalationsComponent, NgTemplateOutlet, StatusIndicatorComponent],
  templateUrl: './goal-problems.html',
  styleUrl: './goal-problems.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalProblemsComponent {
  readonly projectId = input.required<string>();
  /** The status route's problems; null while the status loads or when it failed. */
  readonly problems = input<readonly GoalProblem[] | null>(null);
  readonly problemsFailed = input(false);
  /** The goal's decisions; null while they load or when they failed. */
  readonly decisions = input<readonly GoalDecision[] | null>(null);
  readonly decisionsFailed = input(false);
  readonly reloadDecisions = output<void>();

  readonly now = inject(NowTickService).now;
  readonly split = computed(() => otherDecisions(this.decisions() ?? []));
  readonly summary = computed(() => {
    const problems = this.problems();
    const open = (this.decisions() ?? []).filter(decision => decision.status === 'open').length;
    const parts = [
      problems ? `${problems.length} ${problems.length === 1 ? 'problem' : 'problems'}` : null,
      this.decisions() ? `${open} open ${open === 1 ? 'decision' : 'decisions'}` : null,
    ].filter(part => part !== null);
    return parts.join(', ');
  });
  readonly problemState = problemPresentation;
  readonly decisionState = decisionStatePresentation;
  readonly deciderLabel = deciderLabel;
  readonly elapsedLabel = elapsedLabel;

  problemHref(problem: GoalProblem): string | null {
    switch (problemTarget(problem)) {
      case 'card': return withRouteSegment('', taskPanePath(problem.ref, null));
      case 'goal': return goalHref({ projectName: this.projectId(), goalKey: problem.ref });
      default: return null;
    }
  }

  onItLabel(onIt: string | null): string {
    return onIt?.trim() ? teamMemberLabel(onIt.trim()) : 'nobody named';
  }
}

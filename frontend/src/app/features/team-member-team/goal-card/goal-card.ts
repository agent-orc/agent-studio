import { DatePipe, TitleCasePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { GoalResponsibleComponent } from '../../goals';
import { GoalDocument, GoalView, goalStateLabel, goalStateTone, healthLabel, healthTone, lastStateChange, teamMemberLabel, transitionLabel } from '../goals-view/goals.model';

/** One read-only Goal: identity, state, governance marks, the check or measure, the last change and its Dossiers. */
@Component({ selector: 'app-goal-card', standalone: true, imports: [DatePipe, GoalResponsibleComponent, TitleCasePipe, StatusIndicatorComponent],
  templateUrl: './goal-card.html', styleUrl: './goal-card.scss', changeDetection: ChangeDetectionStrategy.OnPush })
export class GoalCardComponent {
  readonly goal = input.required<GoalView>();
  readonly openDocument = output<GoalDocument>();
  readonly showOpenGoal = input(false);
  readonly inspector = input(false);
  readonly openGoal = output<string>();
  readonly showInGraph = output<string>();
  /** The project whose Owner may choose a responsible member here; null shows none of it. */
  readonly projectId = input<string | null>(null);
  readonly chosen = output<GoalView>();
  readonly healthLabel = healthLabel;
  readonly healthTone = healthTone;
  readonly transitionLabel = transitionLabel;
  readonly guardrail = computed(() => this.goal().type === 'guardrail');
  readonly stateLabel = computed(() => goalStateLabel(this.goal().state));
  readonly stateTone = computed(() => goalStateTone(this.goal()));
  readonly lastChange = computed(() => lastStateChange(this.goal()));
  readonly contributors = computed(() => this.goal().contributors.map((id, index) => {
    const name = this.goal().contributorNames?.[index];
    return name && name !== id ? name : teamMemberLabel(id);
  }).join(', '));
}

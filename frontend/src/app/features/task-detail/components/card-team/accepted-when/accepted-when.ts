import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { CardTeamView } from '../../../../../models/card-team.model';
import type { TaskInfo } from '../../../../../models/task.model';
import { conditionText, conditionsNote, objects, proofText } from '../card-team-text';
import { ConditionObjectionComponent } from '../condition-objection/condition-objection';

/** The acceptance conditions of the brief, each with what proves it, on Overview (AGT-5870). */
@Component({
  selector: 'app-accepted-when',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ConditionObjectionComponent, StatusIndicatorComponent],
  templateUrl: './accepted-when.html',
  styleUrl: './accepted-when.scss',
})
export class AcceptedWhenComponent {
  readonly info = input.required<TaskInfo>();
  readonly team = input.required<CardTeamView>();
  readonly checked = output<void>();

  protected readonly state = conditionText;
  protected readonly proof = proofText;
  protected readonly objects = objects;
  protected readonly note = computed(() => conditionsNote(this.team().conditions, this.team().rounds.length > 0));
}

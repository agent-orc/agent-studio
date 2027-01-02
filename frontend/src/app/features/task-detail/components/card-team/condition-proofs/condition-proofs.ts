import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { CardTeamView } from '../../../../../models/card-team.model';
import { conditionText, conditionsNote, proofText } from '../card-team-text';

/** The test, file, picture or command behind each acceptance condition, on the Tests tab (AGT-5870). */
@Component({
  selector: 'app-condition-proofs',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './condition-proofs.html',
  styleUrl: './condition-proofs.scss',
})
export class ConditionProofsComponent {
  readonly team = input.required<CardTeamView>();

  protected readonly state = conditionText;
  protected readonly proof = proofText;
  protected readonly items = computed(() => this.team().conditions.items);
  protected readonly note = computed(() => conditionsNote(this.team().conditions, this.team().rounds.length > 0));
}

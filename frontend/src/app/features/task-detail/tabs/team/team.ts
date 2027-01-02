import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { CardChatService } from '../../../../services/card-chat.service';
import { CardStatementsComponent } from '../../components/card-team/card-statements/card-statements';
import { ReviewChecksComponent } from '../../components/card-team/review-checks/review-checks';
import { ReviewRoundComponent } from '../../components/card-team/review-round/review-round';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskPromptSectionComponent } from '../prompt/prompt';

/** What the team says, what each review checked, one round in words, and its findings (AGT-5870). */
@Component({
  selector: 'app-task-team-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CardStatementsComponent, LoadingSurfaceComponent, ReviewChecksComponent, ReviewRoundComponent, TaskPromptSectionComponent],
  templateUrl: './team.html',
  styleUrl: './team.scss',
})
export class TaskTeamTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  protected readonly chat = inject(CardChatService);

  /** The round the person clicked; another card starts with its last round. */
  protected readonly chosen = linkedSignal<string, string | null>({
    source: () => this.card().detail().info.id, computation: () => null,
  });
  protected readonly round = computed(() => {
    const rounds = this.card().team.value()?.rounds ?? [];
    return rounds.find(round => round.attemptId === this.chosen()) ?? rounds.at(-1) ?? null;
  });
}

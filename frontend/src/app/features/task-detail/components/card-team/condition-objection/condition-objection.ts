import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import type { CardCondition, CardConditions } from '../../../../../models/card-team.model';
import type { TaskInfo } from '../../../../../models/task.model';
import { serverErrorMessage } from '../../../../../utils/server-error-message';
import { CardConditionService } from '../../../services/card-condition.service';
import { conditionText, proofText } from '../card-team-text';

/** Mirrors `CardTeamEndpoints.ReasonLimit`. */
const REASON_LIMIT = 500;

/**
 * The objection of a review to one acceptance condition, and the later check that answered it
 * (AGT-5870). The words of the review stay readable. Who may accept the card can answer here.
 */
@Component({
  selector: 'app-condition-objection',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, PendingButtonDirective],
  templateUrl: './condition-objection.html',
  styleUrl: './condition-objection.scss',
})
export class ConditionObjectionComponent {
  private readonly service = inject(CardConditionService);
  readonly info = input.required<TaskInfo>();
  readonly conditions = input.required<CardConditions>();
  readonly condition = input.required<CardCondition>();
  readonly mayCheck = input(false);
  /** Names the condition, where the box does not stand below it. */
  readonly named = input(false);
  readonly checked = output<void>();

  protected readonly limit = REASON_LIMIT;
  protected readonly answering = signal(false);
  protected readonly reason = signal('');
  protected readonly saving = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly fieldId = computed(() => `condition-reason-${this.condition().number}`);
  protected readonly said = computed(() => `${conditionText(this.condition().state).label}: ${proofText(this.condition())}`);

  protected onReason(event: Event): void {
    this.reason.set((event.target as HTMLTextAreaElement).value);
  }

  protected cancel(): void {
    this.answering.set(false);
    this.reason.set('');
    this.error.set(null);
  }

  protected save(): void {
    const { attemptId } = this.conditions();
    const reason = this.reason().trim();
    if (!attemptId || !reason || this.saving()) return;
    this.saving.set(true);
    this.error.set(null);
    this.service.check(this.info(), attemptId, this.condition().number, reason).subscribe({
      next: () => {
        this.saving.set(false);
        this.cancel();
        this.checked.emit();
      },
      error: (error: unknown) => {
        this.saving.set(false);
        this.error.set(serverErrorMessage(error, 'The answer was not saved.'));
      },
    });
  }
}

import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { TaskInfo } from '../../../../../models/task.model';
import { ReviewerSession } from '../../../../../services/reviewer-session.service';
import { TaskSectionAccessService } from '../../../../../services/task-section-access.service';
import { TaskService } from '../../../../../services/task.service';
import { serverErrorMessage } from '../../../../../utils/server-error-message';
import { GraphMentionsDirective } from '../../../../focus-graph/references/graph-mention-picker/graph-mention-picker';
import type { StudioTabTriage } from '../../../state/task-toolbar.model';

/** Mirrors `HumanReviewDecisionEndpoints.MaxNoteLength`. */
const MAX_NOTE_LENGTH = 4000;

/**
 * Accept or send back a card in Human Review. Accept is the lane action of the head, with its checks. A
 * person who only reviews has no lane action, so both decisions go to the review route (AGT-3670).
 */
@Component({
  selector: 'app-card-review-actions',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [GraphMentionsDirective, PendingButtonDirective],
  templateUrl: './card-review-actions.html',
  styleUrl: './card-review-actions.scss',
})
export class CardReviewActionsComponent {
  private readonly tasks = inject(TaskService);
  private readonly notifications = inject(NotificationService);
  private readonly reviewer = inject(ReviewerSession);
  /** A Product session may accept and may not send back; the server refuses it. */
  protected readonly mayReturn = computed(() => !this.access.productSession());
  private readonly access = inject(TaskSectionAccessService);

  readonly info = input.required<TaskInfo>();
  /** The lane actions of the head; null while the page has none. */
  readonly triage = input<StudioTabTriage | null>(null);
  readonly disabled = input(false);
  /** The person accepts with the lane action of the head. */
  readonly accept = output<void>();
  /** The server took a decision of this panel. */
  readonly decided = output<void>();

  protected readonly maxNoteLength = MAX_NOTE_LENGTH;
  private readonly reviewsOnly = computed(() => this.reviewer.reviewsOnly(this.info().projectName));
  protected readonly sendingBack = signal(false);
  protected readonly note = signal('');
  private readonly pending = signal<'accept' | 'send-back' | null>(null);
  protected readonly error = signal<string | null>(null);

  protected readonly accepting = computed(() => this.pending() === 'accept' || this.triage()?.actingId === 'mark-done');
  protected readonly returning = computed(() => this.pending() === 'send-back');
  protected readonly busy = computed(() => this.disabled() || this.pending() !== null || (this.triage()?.actingId ?? null) !== null);
  /** The same rule as the button in the head. */
  protected readonly acceptHeld = computed(() => {
    if (this.reviewsOnly()) return false;
    const triage = this.triage();
    return triage?.primaryId !== 'mark-done' || triage.awaitingGit || triage.blockedByIntegration
      || !!triage.blockedByDecision || !!triage.refusal?.replacesAccept;
  });

  protected openSendBack(): void {
    this.error.set(null);
    this.sendingBack.set(true);
  }

  protected cancel(): void {
    this.sendingBack.set(false);
    this.note.set('');
    this.error.set(null);
  }

  protected onNote(event: Event): void {
    this.note.set((event.target as HTMLTextAreaElement).value);
  }

  protected onAccept(): void {
    if (this.busy() || this.acceptHeld()) return;
    if (!this.reviewsOnly()) return this.accept.emit();
    this.decide('accept');
  }

  protected sendBack(): void {
    if (!this.busy() && this.note().trim()) this.decide('send-back');
  }

  private decide(decision: 'accept' | 'send-back'): void {
    const { id, watchPath } = this.info();
    const accept = decision === 'accept';
    this.pending.set(decision);
    this.error.set(null);
    (accept ? this.tasks.acceptHumanReview(id, watchPath ?? undefined)
      : this.tasks.sendBackHumanReview(id, this.note().trim(), watchPath ?? undefined)).subscribe({
      next: () => {
        this.pending.set(null);
        this.cancel();
        this.notifications.success(accept ? 'Accepted. The card moved to Accepted.'
          : 'Sent back. The card moved to Ready with your note for the next run.');
        this.tasks.refresh(true);
        this.decided.emit();
      },
      error: (err: unknown) => {
        this.pending.set(null);
        const message = serverErrorMessage(err, accept ? 'The card was not accepted.' : 'The card was not sent back.');
        this.error.set(message);
        this.notifications.error(message, accept ? 'Accept refused' : 'Send back refused');
      },
    });
  }
}

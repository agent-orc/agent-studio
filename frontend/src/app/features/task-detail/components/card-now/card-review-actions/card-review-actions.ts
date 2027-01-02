import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, linkedSignal, output, signal } from '@angular/core';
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

type Decision = 'accept' | 'send-back';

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
  private destroyed = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => { this.destroyed = true; });
  }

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
  /** The page keeps this panel from card to card, so everything a person leaves here belongs to one key. */
  private readonly taskKey = computed(() => this.info().taskKey);
  protected readonly sendingBack = linkedSignal({ source: this.taskKey, computation: () => false });
  protected readonly note = linkedSignal({ source: this.taskKey, computation: () => '' });
  protected readonly error = linkedSignal<string, string | null>({ source: this.taskKey, computation: () => null });
  /** The decision the server still works on, per card. */
  private readonly running = signal<ReadonlyMap<string, Decision>>(new Map());
  private readonly pending = computed(() => this.running().get(this.taskKey()) ?? null);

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

  private decide(decision: Decision): void {
    const { id, watchPath, taskKey } = this.info();
    const accept = decision === 'accept';
    this.track(taskKey, decision);
    this.error.set(null);
    (accept ? this.tasks.acceptHumanReview(id, watchPath ?? undefined)
      : this.tasks.sendBackHumanReview(id, this.note().trim(), watchPath ?? undefined)).subscribe({
      next: () => {
        this.track(taskKey, null);
        this.notifications.success(accept ? 'Accepted. The card moved to Accepted.'
          : 'Sent back. The card moved to Ready with your note for the next run.');
        this.tasks.refresh(true);
        if (!this.shows(taskKey)) return;
        this.cancel();
        this.decided.emit();
      },
      error: (err: unknown) => {
        this.track(taskKey, null);
        const message = serverErrorMessage(err, accept ? 'The card was not accepted.' : 'The card was not sent back.');
        if (this.shows(taskKey)) this.error.set(message);
        this.notifications.error(message, accept ? 'Accept refused' : 'Send back refused');
      },
    });
  }

  /** The person may have moved to another card, or left the page, before the server answers. */
  private shows(taskKey: string): boolean {
    return !this.destroyed && this.taskKey() === taskKey;
  }

  private track(taskKey: string, decision: Decision | null): void {
    this.running.update(running => {
      const next = new Map(running);
      if (decision) next.set(taskKey, decision); else next.delete(taskKey);
      return next;
    });
  }
}

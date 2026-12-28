import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, output, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { Observable } from 'rxjs';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { TaskService } from '../../../services/task.service';
import { ChangePreviewComponent, changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact';
import { presentationDecisionUrl } from '../member-presentation.model';
import { MemberPresentationChangesComponent } from '../member-presentation-changes/member-presentation-changes.component';

/** The parts of the chat proposal this block needs (`GET /api/decision-records/{id}/chat-proposal`). */
interface PresentationProposal {
  readonly id: string;
  readonly contextKey: string;
  readonly args: unknown;
  readonly rationale: string;
  readonly status: string;
  readonly error?: string | null;
  readonly impactPreview?: ChangePreviewRequest | null;
}

/**
 * AGT-5580: the approval block of a member's proposal for its own look and voice, outside the chat.
 * It decides through the same routes as the block in the chat, so both show the same outcome.
 */
@Component({
  selector: 'app-member-presentation-approval',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ChangePreviewComponent, LoadingSurfaceComponent, MemberPresentationChangesComponent, OwnerStepUpComponent],
  templateUrl: './member-presentation-approval.component.html',
  styleUrl: './member-presentation-approval.component.scss',
})
export class MemberPresentationApprovalComponent {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly destroyRef = inject(DestroyRef);
  readonly recordId = input.required<string>();
  /** Off for a closed decision and for everybody but the Owner: only the values of `args` show. */
  readonly canDecide = input(true);
  readonly args = input<unknown>(null);
  /** The decision is closed; the host reads it again. */
  readonly decided = output<void>();

  protected readonly proposal = signal<PresentationProposal | null>(null);
  /** `missing`: the decision is open but its chat has no proposal, so it can only be rejected. */
  protected readonly state = signal<'loading' | 'ready' | 'missing' | 'failed'>('loading');
  protected readonly busy = signal(false);
  /** What the Owner confirms with a second factor before the refused request can be sent again. */
  protected readonly verifying = signal<StepUpTarget | null>(null);
  protected readonly error = signal('');
  private readonly attempt = signal(0);

  constructor() {
    effect(onCleanup => {
      const url = presentationDecisionUrl(this.recordId()) + '/chat-proposal';
      this.attempt();
      if (!this.canDecide()) return;
      untracked(() => {
        this.state.set('loading');
        this.error.set('');
        this.verifying.set(null);
      });
      const request = this.http.get<PresentationProposal>(url).subscribe({
        next: proposal => {
          this.proposal.set(proposal);
          this.error.set(proposal.error ?? '');
          this.state.set('ready');
        },
        error: (error: HttpErrorResponse) => this.state.set(error.status === 404 ? 'missing' : 'failed'),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected retry(): void { this.attempt.update(value => value + 1); }

  protected approve(proposal: PresentationProposal, previewId: string): void {
    this.send(this.tasks.decideChatActionProposal(proposal.contextKey, proposal.id, 'approve', changePreviewHeaders(previewId)),
      'You confirm: approve the proposed look and voice.');
  }

  protected reject(proposal: PresentationProposal | null): void {
    this.send(proposal ? this.tasks.decideChatActionProposal(proposal.contextKey, proposal.id, 'reject')
      : this.http.post(presentationDecisionUrl(this.recordId()) + '/resolve-chat-proposal', { choice: 'reject' }),
      'You confirm: reject the proposed look and voice.');
  }

  private send(request: Observable<unknown>, sentence: string): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    request.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: () => {
        this.busy.set(false);
        this.decided.emit();
      },
      error: (error: HttpErrorResponse) => {
        this.busy.set(false);
        this.verifying.set(refusedStepUp(error, STEP_UP_ACTIONS.teamMemberChange, sentence));
        // A refused save closes the proposal; the message stays and the buttons go.
        const answer = error.error as { error?: string; proposal?: PresentationProposal | null } | null;
        if (answer?.proposal) this.proposal.set(answer.proposal);
        this.error.set(answer?.error || 'The proposal could not be decided. Try again.');
      },
    });
  }
}

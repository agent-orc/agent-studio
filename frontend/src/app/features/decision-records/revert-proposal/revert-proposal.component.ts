import { DecimalPipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { decisionRecordUrl, type DecisionRecord, type RevertProposal } from '../decision-record';

/**
 * AGT-4980: a revert proposal of the Organisation department. It never reverts by itself; the
 * addressee answers with revert or keep, and the server checks who may.
 */
@Component({
  selector: 'app-revert-proposal',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DecimalPipe, PendingButtonDirective, OwnerStepUpComponent],
  templateUrl: './revert-proposal.component.html',
  styleUrl: './revert-proposal.component.scss',
})
export class RevertProposalComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly recordId = input.required<string>();
  readonly proposal = input.required<RevertProposal>();
  /** The record is open and the viewer is the Owner. */
  readonly canDecide = input(false);
  readonly decided = output<DecisionRecord>();
  protected readonly reason = signal('');
  protected readonly saving = signal(false);
  protected readonly error = signal('');
  protected readonly verification = signal<StepUpTarget | null>(null);

  protected decide(choice: 'revert' | 'keep'): void {
    if (!this.canDecide() || this.saving()) return;
    const id = this.recordId();
    this.saving.set(true);
    this.error.set('');
    this.http.post<DecisionRecord>(decisionRecordUrl(id) + '/revert', { choice, reason: this.reason().trim() || null })
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: updated => {
          this.saving.set(false);
          this.reason.set('');
          this.decided.emit(updated);
        },
        error: (error: HttpErrorResponse) => {
          this.saving.set(false);
          this.verification.set(refusedStepUp(error, STEP_UP_ACTIONS.teamMemberChange,
            `You confirm: ${choice} the change ${this.proposal().changeDecisionId}.`));
          this.error.set(error.error?.message ?? 'The revert proposal could not be decided.');
        },
      });
  }
}

import { stepUpMessage } from '../../../services/step-up-error';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import type { OperatorApproval } from '../models/operator-approval.model';

const APPROVALS = '/api/auth/iam/operator-approvals';

type LoadState = 'idle' | 'loading' | 'ready' | 'denied' | 'error';
export type ApprovalDecision = 'approve' | 'reject';

/**
 * The Owner's approval requests (SM-5). Approving and rejecting each need a
 * fresh step-up. The server takes the deciding actor from the session.
 * A read refusal clears the protected list.
 */
@Injectable({ providedIn: 'root' })
export class OperatorApprovalsService {
  private readonly http = inject(HttpClient);

  readonly approvals = signal<readonly OperatorApproval[]>([]);
  readonly state = signal<LoadState>('idle');
  private readonly activeDecision = signal<{ id: string; decision: ApprovalDecision } | null>(null);
  readonly pendingDecision = this.activeDecision.asReadonly();
  readonly canDecide = computed(() => this.state() === 'ready' && !this.pendingDecision());
  readonly readError = signal<string | null>(null);
  readonly decisionErrors = signal<Readonly<Record<string, string>>>({});

  async load(): Promise<void> {
    if (this.pendingDecision() || this.state() === 'loading') return;
    await this.read();
  }

  private async read(): Promise<void> {
    this.state.set('loading');
    this.readError.set(null);
    try {
      this.approvals.set(await firstValueFrom(this.http.get<OperatorApproval[]>(APPROVALS)));
      this.state.set('ready');
    } catch (failure: unknown) {
      const status = failure instanceof HttpErrorResponse ? failure.status : 0;
      this.readError.set(stepUpMessage(failure, 'Approval requests could not be loaded.'));
      if (status === 401 || status === 403 || status === 404) {
        this.approvals.set([]);
        this.state.set('denied');
        return;
      }
      this.state.set('error');
    }
  }

  async decide(approvalId: string, decision: ApprovalDecision, note: string): Promise<OperatorApproval | null> {
    if (!this.canDecide() || !this.approvals().some(approval => approval.id === approvalId && approval.state === 'pending')) return null;
    this.activeDecision.set({ id: approvalId, decision });
    this.decisionErrors.update(errors => {
      const next = { ...errors };
      delete next[approvalId];
      return next;
    });
    try {
      let decided: OperatorApproval | null = null;
      try {
        decided = await firstValueFrom(this.http.post<OperatorApproval>(
          `${APPROVALS}/${encodeURIComponent(approvalId)}/${decision}`, note ? { note } : {}));
        const confirmed = decided;
        this.approvals.update(approvals => approvals.map(approval => approval.id === approvalId ? confirmed : approval));
      } catch (failure: unknown) {
        const action = decision === 'approve' ? 'approval' : 'rejection';
        const reason = stepUpMessage(failure, 'Studio could not confirm the outcome.');
        this.decisionErrors.update(errors => ({ ...errors, [approvalId]: `The ${action} attempt failed. ${reason}` }));
      }
      await this.read();
      return decided;
    } finally {
      this.activeDecision.set(null);
    }
  }
}

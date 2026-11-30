import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { AuthService } from '../../../services/auth.service';
import { getPasskey } from '../../../services/webauthn';
import type { OperatorApproval } from '../models/operator-approval.model';
import type { GrantStepUp } from './standing-grants.service';

const APPROVALS = '/api/auth/iam/operator-approvals';

type LoadState = 'idle' | 'loading' | 'ready' | 'denied' | 'error';
export type ApprovalDecision = 'approve' | 'reject';

/**
 * The Owner's approval requests (SM-5). Approving and rejecting each need a
 * fresh step-up, which this service runs right before the decision. The
 * server takes the deciding actor from the session; nothing here names it.
 * A read refusal clears the protected list.
 */
@Injectable({ providedIn: 'root' })
export class OperatorApprovalsService {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AuthService);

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
      this.readError.set(message(failure, 'Approval requests could not be loaded.'));
      if (status === 401 || status === 403 || status === 404) {
        this.approvals.set([]);
        this.state.set('denied');
        return;
      }
      this.state.set('error');
    }
  }

  async decide(approvalId: string, decision: ApprovalDecision, note: string, stepUp: GrantStepUp): Promise<OperatorApproval | null> {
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
        await this.verify(stepUp);
        decided = await firstValueFrom(this.http.post<OperatorApproval>(
          `${APPROVALS}/${encodeURIComponent(approvalId)}/${decision}`, note ? { note } : {}));
        const confirmed = decided;
        this.approvals.update(approvals => approvals.map(approval => approval.id === approvalId ? confirmed : approval));
      } catch (failure: unknown) {
        const action = decision === 'approve' ? 'approval' : 'rejection';
        const reason = message(failure, 'Studio could not confirm the outcome.');
        this.decisionErrors.update(errors => ({ ...errors, [approvalId]: `The ${action} attempt failed. ${reason}` }));
      }
      await this.read();
      return decided;
    } finally {
      this.activeDecision.set(null);
    }
  }

  private async verify(stepUp: GrantStepUp): Promise<void> {
    if ('passkey' in stepUp) {
      const options = await firstValueFrom(this.auth.passkeyStepUpOptions());
      await firstValueFrom(this.auth.stepUp(undefined, await getPasskey(options)));
    } else {
      await firstValueFrom(this.auth.stepUp(stepUp.code));
    }
  }
}

function message(error: unknown, fallback: string): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { message?: unknown } | null;
    if (body && typeof body.message === 'string' && body.message) return body.message;
  }
  return fallback;
}

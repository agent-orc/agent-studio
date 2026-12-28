import { sendConfirmed, type StepUpRequestContent } from '../../../models/step-up.model';
import { stepUpMessage } from '../../../services/step-up-error';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import type { OperatorApproval, OperatorApprovalDecisionOutcome } from '../models/operator-approval.model';

const APPROVALS = '/api/auth/iam/operator-approvals';

type LoadState = 'idle' | 'loading' | 'ready' | 'denied' | 'error';
export type ApprovalDecision = 'approve' | 'reject';
/** The decision being recorded: one request from its row, or several from the selection (AGT-4748). */
export interface ActiveApprovalDecision { ids: readonly string[]; decision: ApprovalDecision }

/**
 * The Owner's approval requests (SM-5). A request at click is decided with a
 * click; a request at second factor needs a fresh step-up, and one step-up
 * covers a bulk decision of several requests (AGT-4748). The server takes the
 * deciding actor from the session. A read refusal clears the protected list.
 */
@Injectable({ providedIn: 'root' })
export class OperatorApprovalsService {
  private readonly http = inject(HttpClient);

  readonly approvals = signal<readonly OperatorApproval[]>([]);
  readonly state = signal<LoadState>('idle');
  private readonly activeDecision = signal<ActiveApprovalDecision | null>(null);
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

  /**
   * One request decides on its own route, several in one bulk request. A
   * confirmation covers exactly this list with these notes.
   */
  request(items: readonly { id: string; note: string }[], decision: ApprovalDecision): StepUpRequestContent {
    if (items.length === 1) return {
      method: 'POST', url: `${APPROVALS}/${encodeURIComponent(items[0].id)}/${decision}`, body: items[0].note ? { note: items[0].note } : {},
    };
    return {
      method: 'POST', url: `${APPROVALS}/decide`,
      body: { approve: decision === 'approve', items: items.map(item => item.note ? { id: item.id, note: item.note } : { id: item.id }) },
    };
  }

  async decide(approvalId: string, decision: ApprovalDecision, note: string): Promise<OperatorApproval | null> {
    if (!this.canDecide() || !this.isWaiting(approvalId)) return null;
    this.begin([approvalId], decision);
    try {
      let decided: OperatorApproval | null = null;
      try {
        decided = await firstValueFrom(sendConfirmed<OperatorApproval>(this.http,
          this.request([{ id: approvalId, note }], decision)));
        this.replace([decided]);
      } catch (failure: unknown) {
        this.fail([approvalId], decision, stepUpMessage(failure, 'Studio could not confirm the outcome.'));
      }
      await this.read();
      return decided;
    } finally {
      this.activeDecision.set(null);
    }
  }

  /**
   * Decides several waiting requests in one request (AGT-4748). Requests that
   * are no longer waiting keep their refusal on their row; the others are
   * decided. Returns the decided requests.
   */
  async decideMany(items: readonly { id: string; note: string }[], decision: ApprovalDecision): Promise<OperatorApproval[]> {
    const waiting = items.filter(item => this.isWaiting(item.id));
    if (!this.canDecide() || waiting.length === 0) return [];
    const ids = waiting.map(item => item.id);
    this.begin(ids, decision);
    try {
      const decided: OperatorApproval[] = [];
      try {
        const outcomes = await firstValueFrom(sendConfirmed<OperatorApprovalDecisionOutcome[]>(this.http, this.request(waiting, decision)));
        for (const outcome of outcomes) {
          if (outcome.approval) decided.push(outcome.approval);
          else this.fail([outcome.id], decision, outcome.message ?? 'Studio could not decide this request.');
        }
        this.replace(decided);
      } catch (failure: unknown) {
        this.fail(ids, decision, stepUpMessage(failure, 'Studio could not confirm the outcome.'));
      }
      await this.read();
      return decided;
    } finally {
      this.activeDecision.set(null);
    }
  }

  private isWaiting(id: string): boolean {
    return this.approvals().some(approval => approval.id === id && approval.state === 'pending');
  }

  private begin(ids: readonly string[], decision: ApprovalDecision): void {
    this.activeDecision.set({ ids, decision });
    this.decisionErrors.update(errors => Object.fromEntries(Object.entries(errors).filter(([id]) => !ids.includes(id))));
  }

  private replace(decided: readonly OperatorApproval[]): void {
    const byId = new Map(decided.map(approval => [approval.id, approval]));
    this.approvals.update(approvals => approvals.map(approval => byId.get(approval.id) ?? approval));
  }

  private fail(ids: readonly string[], decision: ApprovalDecision, reason: string): void {
    const action = decision === 'approve' ? 'confirmation' : 'denial';
    this.decisionErrors.update(errors => ({ ...errors, ...Object.fromEntries(ids.map(id => [id, `The ${action} attempt failed. ${reason}`])) }));
  }
}

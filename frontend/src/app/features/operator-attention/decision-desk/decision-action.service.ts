import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { catchError, of, tap, throwError } from 'rxjs';
import { laneName } from '../../../models/lane-presentation';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { DecisionDetail, DecisionLink } from './decision-detail';

export type DeliveryAction = 'accept' | 'accept-with-reason' | 'send-back'
  | 'accept-and-move-gap' | 'accept-and-move-gap-with-override';

export function isDeliveryAction(id: string): id is DeliveryAction {
  return id === 'accept' || id === 'accept-with-reason' || id === 'send-back' || isGapAction(id);
}

export function isGapAction(id: string): id is 'accept-and-move-gap' | 'accept-and-move-gap-with-override' {
  return id === 'accept-and-move-gap' || id === 'accept-and-move-gap-with-override';
}

export interface GapCommand {
  findingId: string;
  targetKey: string | null;
  targetLane: string;
  title: string;
  work: string;
  criterion: string;
}

export interface DeliveryCommand {
  occurrenceId: string;
  revision: string;
  idempotencyKey: string;
  reason: string;
  instruction?: string;
  gap?: GapCommand;
}

export interface DecisionReceipt {
  id: string;
  decisionId?: string | null;
  status: string;
  intent: {
    project: string;
    subjectKey: string;
    occurrenceId: string;
    sourceRevision?: string;
    action: DeliveryAction;
    reason: string;
    instruction?: string | null;
  };
  actor: string;
  recordedAtUtc: string;
  approvalId?: string | null;
  approvedBy?: string | null;
  timeline?: string | null;
  evidence?: DecisionLink[];
  effect?: { lane: string; followUp?: string | null; nextRoundId?: string | null } | null;
  gapFindingId?: string | null;
  gap?: { findingId: string; targetKey: string; link: DecisionLink; created: boolean } | null;
  failure?: unknown;
  uncoveredPublication?: string | null;
  proofRoute?: string | null;
}

export interface DecisionReceiptEntry {
  receipt: DecisionReceipt;
  evidence: DecisionLink[];
}

@Injectable({ providedIn: 'root' })
export class DecisionActionService {
  private readonly http = inject(HttpClient);
  private readonly entries = signal<DecisionReceiptEntry[]>([]);
  readonly receipts = this.entries.asReadonly();

  submit(detail: DecisionDetail, action: DeliveryAction, command: DeliveryCommand, approvalId?: string) {
    const base = '/api/operator/attention/' + encodeURIComponent(detail.project!);
    const url = base + '/cards/' + encodeURIComponent(detail.subjectKey) + '/' + action;
    const headers: Record<string, string> = { 'If-Match': detail.delivery!.cardRevision };
    if (approvalId) headers['X-Operator-Approval'] = approvalId;
    return this.http.post<DecisionReceipt>(url, command, { headers }).pipe(
      catchError((error: unknown) => error instanceof HttpErrorResponse && isReceipt(error.error)
        ? of(error.error) : throwError(() => error)),
      tap(receipt => {
        if (isReceipt(receipt)) this.save(receipt, receipt.evidence?.length ? receipt.evidence : detail.evidence);
      }),
    );
  }

  read(project: string, id: string) {
    return this.http.get<DecisionReceipt>(receiptUrl(project, id)).pipe(tap(receipt => {
      const prior = this.receipts().find(entry => entry.receipt.id === receipt.id);
      this.save(receipt, receipt.evidence?.length ? receipt.evidence : prior?.evidence ?? []);
    }));
  }

  private save(receipt: DecisionReceipt, evidence: DecisionLink[]): void {
    this.entries.update(entries => [{ receipt, evidence }, ...entries.filter(entry => entry.receipt.id !== receipt.id)]);
  }
}

function isReceipt(value: unknown): value is DecisionReceipt {
  return !!value && typeof value === 'object' && 'id' in value && 'status' in value && 'intent' in value;
}

export function receiptUrl(project: string, id: string): string {
  return '/api/operator/attention/' + encodeURIComponent(project) + '/receipts/' + encodeURIComponent(id);
}

export function receiptStatus(receipt: DecisionReceipt): { label: string; tone: StatusTone } {
  switch (receipt.status) {
    case 'applied': return { label: 'Applied', tone: 'success' };
    case 'pending-approval': return { label: 'Pending approval', tone: 'warning' };
    case 'failed': return { label: 'Apply failed', tone: 'danger' };
    case 'refused': return { label: 'Refused', tone: 'warning' };
    default: return { label: 'Awaiting confirmation', tone: 'neutral' };
  }
}

export function receiptEffect(effect: NonNullable<DecisionReceipt['effect']>): string {
  if (effect.followUp === 'queued') return 'Next round queued · ' + laneName(effect.lane);
  if (effect.followUp === 'saved') return 'Round instructions saved · ' + laneName(effect.lane);
  return laneName(effect.lane);
}

export function decisionErrorCode(value: unknown): string | undefined {
  const body = value instanceof HttpErrorResponse ? value.error : value;
  return body?.errorCode ?? body?.error;
}

export function decisionError(value: unknown, fallback: string): string {
  const body = value instanceof HttpErrorResponse ? value.error : value;
  if (typeof body === 'string' && body.trim() && !body.trimStart().startsWith('<')) return body;
  const errors = Array.isArray(body?.errors) ? body.errors.map((entry: { message?: string }) => entry?.message).filter(Boolean) : [];
  return errors.join(' ') || body?.message || body?.reason || body?.detail || body?.error || fallback;
}

export function staleDecision(value: unknown): boolean {
  const code = decisionErrorCode(value);
  return code === 'stale-decision-evidence' || code === 'stale-card-revision' || code === 'stale-revision'
    || (value instanceof HttpErrorResponse && value.status === 412);
}

export function reopenDecisionReceipt(project: string, receipt: string): string {
  const params = new URLSearchParams({ decisionProject: project, decisionReceipt: receipt });
  return '?' + params.toString() + '#/decision-desk';
}

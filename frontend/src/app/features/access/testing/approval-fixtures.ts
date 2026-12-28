import { signal } from '@angular/core';
import { vi } from 'vitest';
import type { OperatorApproval } from '../models/operator-approval.model';
import { OperatorApprovalsService, type ActiveApprovalDecision } from '../services/operator-approvals.service';

export function operatorApproval(overrides: Partial<OperatorApproval> = {}): OperatorApproval {
  return {
    id: 'apr_wait',
    principalId: 'opa_ops',
    principalName: 'studio-operator',
    sessionId: 'ses_morning',
    actor: 'operator-agent:opa_ops/session:ses_morning',
    delegatedBy: 'usr_owner',
    operation: 'data.delete',
    operationTitle: 'Delete data',
    tier: 'T2',
    method: 'DELETE',
    path: '/api/tasks/AGT-12',
    query: '?project=PROJ-001',
    parameters: null,
    parameterDigest: `sha256:${'4c1d'.repeat(16)}`,
    target: 'project:PROJ-001/task:AGT-12',
    instructionSource: 'owner-chat',
    reason: 'Remove the duplicate card',
    requestedAt: '2026-11-04T09:00:00Z',
    expiresAt: '2026-11-04T09:15:00Z',
    state: 'pending',
    decidedBy: null,
    decidedAt: null,
    decisionNote: null,
    approvalExpiresAt: null,
    usedAt: null,
    resultStatus: null,
    cancelledAt: null,
    cancelReason: null,
    explanation: {
      sentence: 'Delete card AGT-12',
      effect: 'The card and its files are gone from Studio.',
      undo: 'Can be undone: no.',
      contentNotice: null,
    },
    ...overrides,
  };
}

/** A signal-backed stand-in for OperatorApprovalsService with a spy decision. */
export function fakeOperatorApprovalsService(approvals: OperatorApproval[] = [operatorApproval()]) {
  return {
    approvals: signal<readonly OperatorApproval[]>(approvals),
    state: signal<'idle' | 'loading' | 'ready' | 'denied' | 'error'>('ready'),
    pendingDecision: signal<ActiveApprovalDecision | null>(null),
    canDecide: signal(true),
    readError: signal<string | null>(null),
    decisionErrors: signal<Readonly<Record<string, string>>>({}),
    request: OperatorApprovalsService.prototype.request,
    load: vi.fn(() => Promise.resolve()),
    decide: vi.fn(() => Promise.resolve(operatorApproval({ state: 'approved' }))),
    decideMany: vi.fn((items: readonly { id: string; note: string }[]) =>
      Promise.resolve(items.map(item => operatorApproval({ id: item.id, state: 'approved' })))),
  };
}

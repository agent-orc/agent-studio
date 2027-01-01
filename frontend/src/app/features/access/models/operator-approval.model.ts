import { routeSegmentOf } from '../../../core/navigation/url-hash.util';
import type { OperatorTier } from './standing-grant.model';

/**
 * Wire types of the Owner's approval requests (SM-5, `/api/auth/iam/operator-approvals`):
 * a T2 request of an operator session waits here until the Owner approves or
 * rejects it after a step-up. An approval runs the exact request once, within
 * 15 minutes.
 */

export type OperatorApprovalState = 'pending' | 'approved' | 'rejected' | 'used' | 'expired' | 'cancelled';
/** The Owner's confirmation level an operator request waits at (AGT-4747); a click request needs no step-up. */
export type OperatorConfirmationLevel = 'free' | 'click' | 'second-factor';
export type InstructionSource = 'owner-chat' | 'card' | 'repository-file' | 'web-page' | 'log' | 'unstated';

/**
 * An approval in plain words (AGT-5467). The server writes it from the bound
 * request and never from text of the agent.
 */
interface OperatorApprovalExplanation {
  sentence: string;
  effect: string;
  /** A complete text, such as "Can be undone: yes, by moving the card back." */
  undo: string;
  /** What the person cannot see of the request, or null when all of it is shown. */
  contentNotice: string | null;
}

export interface OperatorApproval {
  id: string;
  principalId: string;
  principalName: string | null;
  sessionId: string;
  actor: string;
  delegatedBy: string;
  operation: string;
  operationTitle: string;
  tier: OperatorTier;
  method: string;
  path: string;
  query: string;
  /** The request body as the Owner reviews it, with secret-like values masked; the digest binds the exact bytes. */
  parameters: string | null;
  parameterDigest: string;
  target: string | null;
  instructionSource: InstructionSource;
  reason: string | null;
  requestedAt: string;
  expiresAt: string;
  state: OperatorApprovalState;
  decidedBy: string | null;
  decidedAt: string | null;
  decisionNote: string | null;
  approvalExpiresAt: string | null;
  usedAt: string | null;
  resultStatus: number | null;
  cancelledAt: string | null;
  cancelReason: string | null;
  /** Missing from a server before AGT-4747; such a request is decided with a second factor. */
  level?: OperatorConfirmationLevel;
  explanation: OperatorApprovalExplanation;
}

const APPROVAL_OCCURRENCE = 'operator-approval.pending|';

/** The approval behind an attention item, or null when the item is something else. */
export function approvalIdFromOccurrence(occurrenceId: string): string | null {
  return occurrenceId.startsWith(APPROVAL_OCCURRENCE) ? occurrenceId.slice(APPROVAL_OCCURRENCE.length) : null;
}

/** One request of a bulk decision (`POST /api/auth/iam/operator-approvals/decide`): decided, or refused with its reason. */
export interface OperatorApprovalDecisionOutcome {
  id: string;
  approval: OperatorApproval | null;
  error: string | null;
  message: string | null;
}

const LEVEL_LABELS: Record<OperatorConfirmationLevel, string> = {
  free: 'Free',
  click: 'Click',
  'second-factor': 'Second factor',
};

/** True when deciding the request needs a fresh second factor; a missing or unknown level reads as second factor. */
export function needsSecondFactor(approval: Pick<OperatorApproval, 'level'>): boolean {
  return approval.level !== 'click' && approval.level !== 'free';
}

/** The level as the approval list names it; an unknown or missing level reads as second factor. */
export function confirmationLevelLabel(level: OperatorConfirmationLevel | null | undefined): string {
  return level && level in LEVEL_LABELS ? LEVEL_LABELS[level] : LEVEL_LABELS['second-factor'];
}

const SOURCE_LABELS: Record<InstructionSource, string> = {
  'owner-chat': 'Owner chat',
  card: 'Card',
  'repository-file': 'Repository file',
  'web-page': 'Web page',
  log: 'Log',
  unstated: 'Not stated',
};

const STATE_LABELS: Record<OperatorApprovalState, string> = {
  pending: 'Waiting for you',
  approved: 'Approved',
  rejected: 'Rejected',
  used: 'Executed',
  expired: 'Expired',
  cancelled: 'Cancelled',
};

export function instructionSourceLabel(source: InstructionSource): string {
  return SOURCE_LABELS[source] ?? source;
}

/** Only the Owner's own chat is a trusted channel; anything else is content that can propose, never authorize. */
export function isUntrustedSource(source: InstructionSource): boolean {
  return source !== 'owner-chat';
}

export function approvalStateLabel(state: OperatorApprovalState): string {
  return STATE_LABELS[state] ?? state;
}

/** What the person confirms before a decision; every place that decides an approval shows the same sentence. */
export function approvalDecisionSentence(targets: readonly OperatorApproval[], decision: 'approve' | 'reject'): string {
  const verb = decision === 'approve' ? 'approve' : 'deny';
  const titles = targets.map(approval => approval.operationTitle).join(', ');
  return targets.length === 1
    ? `You confirm: ${verb} ${titles} for ${targets[0].principalName ?? targets[0].principalId}: ${targets[0].explanation.sentence}.`
    : `You confirm: ${verb} these ${targets.length} requests: ${titles}.`;
}

/** Pending requests first, oldest first so the next to expire leads; then decided ones, newest first. */
export function orderedApprovals(approvals: readonly OperatorApproval[]): { pending: OperatorApproval[]; decided: OperatorApproval[] } {
  const pending = approvals.filter(approval => approval.state === 'pending')
    .sort((left, right) => left.requestedAt.localeCompare(right.requestedAt));
  const decided = approvals.filter(approval => approval.state !== 'pending')
    .sort((left, right) => (right.decidedAt ?? right.requestedAt).localeCompare(left.decidedAt ?? left.requestedAt));
  return { pending, decided };
}

/** The request line as the operator session sent it, for example `DELETE /api/tasks/AGT-12?project=PROJ-001`. */
export function requestLine(approval: OperatorApproval): string {
  return `${approval.method} ${approval.path}${approval.query}`;
}

/** What happened after the decision, in one phrase. */
export function approvalResult(approval: OperatorApproval): string {
  if (approval.state === 'used') {
    const status = approval.resultStatus;
    return status === null ? 'Running' : status >= 200 && status < 300 ? `Ran, answered ${status}` : `Ran, refused with ${status}`;
  }
  if (approval.state === 'cancelled') return approval.cancelReason ?? 'Cancelled';
  if (approval.state === 'expired') return approval.decidedAt ? 'Not run within 15 minutes' : 'Not decided within 15 minutes';
  if (approval.state === 'rejected') return approval.decisionNote ?? 'Rejected';
  if (approval.state === 'approved') return 'Waiting for the agent to run it';
  return '';
}

/** One query parameter of the hash route, such as `approval` in `#/workspace/settings/access?approval=<id>`, or `null`. */
export function hashRouteParam(hash: string, name: string): string | null {
  const route = routeSegmentOf(hash);
  const queryIndex = route?.indexOf('?') ?? -1;
  if (!route || queryIndex < 0) return null;
  return new URLSearchParams(route.slice(queryIndex + 1)).get(name) || null;
}

/** The approval a link such as `#/workspace/settings/access?approval=<id>` points at, or `null`. */
export function approvalIdFromHash(hash: string): string | null {
  return hashRouteParam(hash, 'approval');
}

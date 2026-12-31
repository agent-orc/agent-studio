import type { WorkbenchDecisionKind, WorkbenchDecisionResponse } from '../../../models/project-docs.model';
import type { TaskDeliveryClaimAnswer, ReviewAttempt, ReviewProjectionView } from '../../../models/task.model';
import type { AcceptanceReadinessItem } from '../../acceptance-readiness';
import type { TaskCommitInfo, TaskIntegrationStatus, TaskIntegrationVerification } from '../../git';
import type { OperatorAttentionItem } from '../models/operator-attention.model';

export interface DecisionEvidence<T> {
  state: 'known' | 'unavailable' | 'inapplicable';
  value?: T | null;
  explanation?: string | null;
}

export interface DecisionLink { label: string; href: string }
interface WaitingCard {
  key: string;
  link?: DecisionLink | null;
  title?: string | null;
  finished?: boolean;
}
export interface DecisionTaskLink { id: string; project: string }
interface DecisionBriefLine { sentence?: string | null; source?: DecisionLink | null }
export interface DecisionBrief {
  state: string;
  goal: DecisionBriefLine;
  expectedOutput: DecisionBriefLine;
  acceptance: DecisionBriefLine;
}
interface DecisionOption {
  id: string;
  label: string;
  consequences?: string | null;
  effort?: string | null;
  risk?: string | null;
}
export interface DossierPoint { id: string; occurrenceId: string; question?: string | null }
export interface RecordedChoice {
  optionIds: string[];
  reason: DecisionEvidence<string>;
  actor?: string | null;
  at?: string | null;
  effect?: string | null;
  effectReason?: string | null;
  affectedCards?: WaitingCard[];
  /** The answer stands in `reason` in the person's own words; `optionIds` is empty then. */
  ownAnswer?: boolean;
}
export interface GapTarget {
  key: string;
  title: string;
  lane: string;
  link: DecisionLink;
}
export interface GapFinding {
  id: string;
  aspect: string;
  status: string;
  finding: string;
  runAttemptId: string;
  reviewAttemptId: string;
  result: string;
  report?: DecisionLink | null;
  requiresOverride: boolean;
  targetFixed: boolean;
  target?: GapTarget | null;
  saved?: { targetTitle: string; work: string; criterion: string; reason: string } | null;
}
export interface DecisionCommit {
  commit: TaskCommitInfo;
  files: DecisionLink;
  fileCount?: number;
  author?: string | null;
}
export interface DecisionDelivery {
  cardRevision: string;
  /** Full list sizes; the default answer lists at most 50 entries of each. */
  totals?: {
    results: number; commits: number; reviewAttempts: number; followUps: number;
    gapFindings: number; gapTargets: number; evidence: number;
  } | null;
  gapTransfer?: { findings: GapFinding[]; targets: GapTarget[] } | null;
  brief: {
    original: DecisionBrief;
    current?: DecisionBrief | null;
    difference?: DecisionLink | null;
    currentVersion?: string | null;
    deliveryVersion?: string | null;
    reviewVersion?: string | null;
  };
  reviewSubject: DecisionEvidence<{ resultSha: string; runAttemptId: string }>;
  results: DecisionEvidence<{ path: string; sizeBytes: number; link: DecisionLink }[]>;
  commits: DecisionEvidence<DecisionCommit[]>;
  publication: DecisionEvidence<TaskDeliveryClaimAnswer>;
  integration: DecisionEvidence<TaskIntegrationStatus>;
  coveringProof: DecisionEvidence<TaskIntegrationVerification>;
  currentReview: DecisionEvidence<ReviewAttempt>;
  review: ReviewProjectionView;
  readiness?: AcceptanceReadinessItem | null;
  stop?: {
    code: string;
    reason: string;
    plainReason?: string;
    aspect?: string | null;
    runAttemptId?: string | null;
    reviewAttemptId?: string | null;
    reviewedAtUtc?: string | null;
    report?: DecisionLink | null;
    missingReport?: string | null;
    uncoveredPublication?: string | null;
  } | null;
  followUps: DecisionEvidence<{ findingId: string; title: string; key: string; link?: DecisionLink | null }[]>;
}

export interface DecisionPersonStep {
  kind: 'publication-proof' | 'team-member-activation' | 'approval' | 'runner-principal'
    | 'host-enrollment' | 'provider-sign-in' | 'host';
  status: 'required' | 'running' | 'waiting' | 'observed';
  title: string;
  subject: string;
  actor?: string | null;
  canAct: boolean;
  instruction?: string | null;
  surface?: DecisionLink | null;
  request?: string | null;
  evidence: { label: string; value: string }[];
  success: string;
  recheck: string;
}

export interface DecisionDetail {
  occurrenceId: string;
  subjectKind: DecisionDetailQuery['subjectKind'];
  subjectKey: string;
  project?: string | null;
  revision: string;
  title: string;
  owner: DecisionLink;
  question?: string | null;
  requester: DecisionEvidence<string>;
  whyNow: string;
  plainReason?: string;
  observedAt?: string | null;
  whatWaits: DecisionEvidence<WaitingCard[]>;
  noAnswerOutcome: DecisionEvidence<string>;
  noAnswerAt: DecisionEvidence<string>;
  options: DecisionOption[];
  recommendation: DecisionEvidence<{ optionId: string; reason: DecisionEvidence<string>; provenance: DecisionLink }>;
  permittedActions: { id: string; owner: DecisionLink; requiresReason: boolean }[];
  safeChoice: DecisionEvidence<string>;
  evidence: DecisionLink[];
  recordedChoice: DecisionEvidence<RecordedChoice>;
  decisionId?: string | null;
  decisionKind?: WorkbenchDecisionKind | null;
  requiredDecider?: string | null;
  /** The decision takes an answer in the person's own words instead of an option. */
  acceptsOwnAnswer?: boolean;
  cardRevision?: string | null;
  dossierRevision?: string | null;
  dossierFingerprint?: string | null;
  dossierResponses?: WorkbenchDecisionResponse[] | null;
  decisionPoints?: DossierPoint[] | null;
  dueState?: string | null;
  dueAt?: string | null;
  delivery?: DecisionDelivery | null;
  personStep?: DecisionPersonStep | null;
}

export interface DecisionDetailQuery {
  occurrenceId: string;
  subjectKind: 'card' | 'attention' | 'dossier' | 'sub-app';
  subjectKey: string;
  project: string | null;
  decisionId?: string;
  allEntries?: boolean;
}

export function decisionDetailQuery(item: OperatorAttentionItem, point?: DossierPoint | null): DecisionDetailQuery {
  if (item.dossierId) {
    return {
      occurrenceId: point?.occurrenceId ?? `dossier|${item.dossierId}|`,
      subjectKind: 'dossier', subjectKey: item.dossierId, project: item.project,
      ...(point ? { decisionId: point.id } : {}),
    };
  }
  // Some installation and project signals attach a card for context. The
  // attention subject remains the owning occurrence for such a signal.
  if (item.project && item.cardKey && ['human-review.ready', 'escalation.opened',
    'decision-card.opened', 'push.blocked'].includes(item.type)) {
    return { occurrenceId: item.id, subjectKind: 'card', subjectKey: item.cardKey, project: item.project };
  }
  return { occurrenceId: item.id, subjectKind: 'attention', subjectKey: item.id, project: item.project };
}

export const deliveryActionLabels: Readonly<Record<string, string>> = {
  accept: 'Accept as delivered',
  'send-back': 'Send back for another round',
  'accept-with-reason': 'Accept with an exception',
  'accept-and-move-gap': 'Accept and move gap',
  'accept-and-move-gap-with-override': 'Accept and move gap',
};

export function evidenceValue<T>(evidence?: DecisionEvidence<T> | null): T | null {
  return evidence?.state === 'known' ? evidence.value ?? null : null;
}

export function evidenceHref(link: DecisionLink): string | null {
  if (/^\/api\//.test(link.href)) return link.href;
  if (/^\/(workspace\/settings|projects)\//.test(link.href)) return '#' + link.href;
  return null;
}

export function decisionTaskLink(link?: DecisionLink | null): DecisionTaskLink | undefined {
  const match = /^\/api\/tasks\/([^/?#]+)\?([^#]+)$/.exec(link?.href ?? '');
  if (!match) return;
  const project = new URLSearchParams(match[2]).get('project');
  if (!project) return;
  try {
    return { id: decodeURIComponent(match[1]), project };
  } catch {
    return;
  }
}

export function decisionChoiceEffect(choice: RecordedChoice): string {
  switch (choice.effect) {
    case 'linked-cards': return 'Applied · Linked cards updated';
    case 'created-cards': return 'Applied · Implementation cards created';
    case 'nothing-to-apply': return 'Recorded · No card changes';
    case 'apply-failed': return 'Apply failed';
    case 'created-card': return 'Applied · Feature card created';
    case 'archived': return 'Applied · Dossier archived';
    default: return 'Choice recorded';
  }
}

export function decisionSubject(detail: DecisionDetail): DecisionDetailQuery {
  const occurrenceId = detail.subjectKind === 'dossier' && detail.decisionId
    ? `dossier|${detail.subjectKey}|${detail.decisionId}` : detail.occurrenceId;
  return {
    occurrenceId, subjectKind: detail.subjectKind, subjectKey: detail.subjectKey,
    project: detail.project ?? null, ...(detail.decisionId ? { decisionId: detail.decisionId } : {}),
  };
}
export function decisionOptions(detail: DecisionDetail): DecisionOption[] {
  const supplied = new Set(detail.options.map(option => option.id));
  const mapped = detail.permittedActions
    .filter(action => deliveryActionLabels[action.id] && !supplied.has(action.id))
    .map(action => ({
      id: action.id,
      label: deliveryActionLabels[action.id],
      ...(action.requiresReason ? { consequences: 'Requires a written reason.' } : {}),
    }));
  return [...detail.options, ...mapped.filter((option, index) => mapped.findIndex(other => other.label === option.label) === index)];
}

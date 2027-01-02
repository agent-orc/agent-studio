import type { RunnerEnrollmentRequest } from '../../access';
import { laneName } from '../../../models/lane-presentation';
import { TaskState } from '../../../models/task.model';
import type { TeamStandstill } from '../../../models/team-standstill.model';

/** One open fact of the operator decision stream (`GET /api/operator/attention`). */
export interface OperatorAttentionItem {
  /** Occurrence key: stable until the fact clears. */
  id: string;
  type: string;
  isDecision?: boolean;
  decisionId?: string | null;
  canDismiss?: boolean;
  project: string | null;
  cardKey: string | null;
  title?: string | null;
  dossierId?: string | null;
  cards: string[];
  reason: string;
  /** AGT-5405: the reason for a person who does not know the code. Older servers do not send it. */
  plainReason?: string;
  observedAt: string;
  suggestedOperations: string[];
  enrollmentRequest?: RunnerEnrollmentRequest | null;
  ownerOptions?: { id: string; label: string; recommended: boolean }[] | null;
  evidence?: { label: string; href: string }[];
  /** AGT-5018: a Human review occurrence of a concept card waiting for its concept review. */
  conceptReview?: boolean;
  /** AGT-5229: the kind of step a held chain head needs. */
  stepCategory?: 'credential-or-login' | 'permission' | 'decision' | 'export-or-data' | 'other' | null;
  /** AGT-5389: what a missing release holds back. */
  pendingRelease?: PendingRelease | null;
  /** AGT-5391: why members of a team stand still. */
  teamStandstill?: TeamStandstill | null;
  /** AGT-5490: why a finished, integrated card waits for the Owner; only the Owner receives it. */
  ownerAcceptance?: OwnerAcceptance | null;
}

/** One reason sentence for a card that only the Owner may accept. It grants nothing: the acceptance route decides. */
interface OwnerAcceptance {
  codes: string[];
  sentence: string;
  /** False while the card has an open question; then its row only opens the card. */
  selectable: boolean;
  shortVersion?: string | null;
  /** A green full check that contains the delivery and ended after its review. */
  laterCheck?: { sentence: string; runId: string; tipSha: string; finishedAtUtc: string; href: string } | null;
}

/** A finished card that is not released, and the cards waiting for it. The counts include cards the reader cannot see. */
export interface PendingRelease {
  jobId: string;
  watchPath: string;
  summary?: string | null;
  waitingCards: { key: string; title: string; project: string; state: string; waitingSince: string; freed: boolean }[];
  waitingCount: number;
  /** Cards that wait for nothing but this release. */
  freedCount: number;
  readyCount: number;
  canRelease: boolean;
  /** AGT-5469: why the green deploy policy holds the release; absent while the project setting is off. */
  policyHold?: string | null;
}

export interface OperatorAttentionResponse {
  items: OperatorAttentionItem[];
  count: number;
  decisionCount?: number;
  noticeCount?: number;
}

/** Older servers return items without the section flag. Dossiers are read separately. */
export function isAttentionDecision(item: OperatorAttentionItem): boolean {
  return item.isDecision ?? (Boolean(item.ownerOptions?.length) || [
    'human-review.ready', 'escalation.opened', 'decision-card.opened', 'dossier.decision-open',
    'runner-enrollment.pending', 'operator-approval.pending', 'elevation.rate-ended', 'audit.alert', 'push.blocked', 'batch.record-unreadable', 'release.pending',
    'provider.sign-in-required', 'team-rights.ending', 'team-standstill',
  ].includes(item.type));
}

/** The decision-event classes of the operator stream, in the order the list shows them. */
export type AttentionClass =
  | 'incident' | 'decision' | 'concept-review' | 'dossier' | 'escalation' | 'human-review' | 'push-blocked' | 'gate-host' | 'post-merge'
  | 'approval' | 'host-enrollment' | 'red-develop' | 'overlap' | 'elevation' | 'integration-hold'
  | 'batch' | 'batch-record' | 'push'
  | 'release' | 'chain-head' | 'capacity' | 'quota'
  | 'sign-in' | 'team-rights' | 'team-standstill' | 'host' | 'disk' | 'review-host' | 'installation' | 'page-speed' | 'other';

/** Where a row's primary action leads. */
export type AttentionTarget = 'card' | 'operations' | 'dossiers' | 'backups' | 'credentials' | 'batch-gate' | 'cli-usage' | 'hosts' | 'activity' | 'access' | 'release' | 'team' | 'page-speed';

export interface AttentionClassSpec {
  readonly key: AttentionClass;
  readonly label: string;
  readonly action: string;
  readonly target: AttentionTarget;
}

const CLASSES: readonly AttentionClassSpec[] = [
  { key: 'host-enrollment', label: 'Host enrollment', action: 'Review enrollment', target: 'access' },
  { key: 'approval', label: 'Operator approvals', action: 'Review approval', target: 'access' },
  // AGT-5480: only the Owner can sign in to a provider again; the row opens the first machine it names.
  { key: 'sign-in', label: 'Provider sign-in', action: 'Open host', target: 'hosts' },
  { key: 'elevation', label: 'Elevated access', action: 'Review elevated sessions', target: 'access' },
  // AGT-5391: members work no more because their permission ended or their sessions fail.
  { key: 'team-standstill', label: 'Team', action: 'Open team page', target: 'team' },
  // AGT-5466: the dated rights of a team end within three days.
  { key: 'team-rights', label: 'Team rights', action: 'Open team page', target: 'team' },
  { key: 'incident', label: 'Environment incidents', action: 'Open incident card', target: 'card' },
  { key: 'decision', label: 'Decision cards', action: 'Decide', target: 'card' },
  // AGT-5018 (owner decision E3): a finished concept card waits here, never in Escalated.
  { key: 'concept-review', label: 'Concept review', action: 'Review concept', target: 'card' },
  { key: 'dossier', label: 'Documents', action: 'Open documents', target: 'dossiers' },
  { key: 'escalation', label: laneName(TaskState.Escalated), action: 'Open card', target: 'card' },
  { key: 'human-review', label: laneName(TaskState.HumanReview), action: 'Review', target: 'card' },
  { key: 'push-blocked', label: 'Push blocked', action: 'Open card', target: 'card' },
  // AGT-3792: the gate host itself, or the RemoteGate:SshHost setting, is the repair.
  { key: 'gate-host', label: 'Gate host unreachable', action: 'Open environment', target: 'hosts' },
  // AGT-3965: a fast or balanced project integrates untested while no post-merge run reports.
  { key: 'post-merge', label: 'Post-merge runs missing', action: 'Open operations', target: 'operations' },
  // RT-1 (AGT-3988): a red develop incident of two hours asks the owner; the repair card holds the evidence.
  { key: 'red-develop', label: 'Develop incidents', action: 'Open repair card', target: 'card' },
  { key: 'integration-hold', label: 'Integration conflict holds', action: 'Open reserving card', target: 'card' },
  { key: 'overlap', label: 'Dispatch overlap', action: 'Open card', target: 'card' },
  { key: 'batch', label: 'Batch needs attention', action: 'Open batch panel', target: 'batch-gate' },
  { key: 'batch-record', label: 'Batch record unreadable', action: 'Open batch gate', target: 'batch-gate' },
  { key: 'push', label: 'Overdue pending push', action: 'Open batch gate', target: 'batch-gate' },
  // AGT-5389: a finished card without its explicit release holds back other cards.
  { key: 'release', label: 'Pending releases', action: 'Review release', target: 'release' },
  // AGT-5229: an escalated or parked card has held Ready cards for over 24 hours; the head needs a step.
  { key: 'chain-head', label: 'Ready cards held by a blocked card', action: 'Open blocking card', target: 'card' },
  { key: 'capacity', label: 'Unused coding capacity', action: 'Open CLI usage', target: 'cli-usage' },
  { key: 'quota', label: 'Quota exhausted or fallback active', action: 'Open CLI usage', target: 'cli-usage' },
  { key: 'disk', label: 'Host disk space low', action: 'Open hosts', target: 'hosts' },
  { key: 'host', label: 'Host not claiming', action: 'Open hosts', target: 'hosts' },
  { key: 'review-host', label: 'Review host differs from Stable', action: 'Update review host', target: 'hosts' },
  { key: 'installation', label: 'Installation', action: 'Open settings', target: 'backups' },
  // AGT-5639: a deploy made a main page slower than its limit.
  { key: 'page-speed', label: 'Speed of the pages', action: 'Open page speed', target: 'page-speed' },
  { key: 'other', label: 'Other', action: 'Open Activity', target: 'activity' },
];

const CLASS_OF_TYPE: Readonly<Record<string, AttentionClass>> = {
  'runner-enrollment.pending': 'host-enrollment',
  'operator-approval.pending': 'approval',
  'host-onboarding.requested': 'host',
  'elevation.rate-ended': 'elevation',
  'team-rights.ending': 'team-rights',
  'team-standstill': 'team-standstill',
  'integration.conflict-hold': 'integration-hold',
  'dispatch.overlap-starved': 'overlap',
  'environment.incident-open': 'incident',
  'decision-card.opened': 'decision',
  'dossier.decision-open': 'dossier',
  'installation.backups': 'installation',
  'installation.credential': 'installation',
  'escalation.opened': 'escalation',
  'human-review.ready': 'human-review',
  'gate-host.unreachable': 'gate-host',
  'post-merge.missing': 'post-merge',
  'post-merge.red-incident': 'red-develop',
  'batch.red': 'batch',
  'batch.isolating': 'batch',
  'batch.running-without-gate': 'batch',
  'batch.record-unreadable': 'batch-record',
  'batch-gate.stuck': 'batch',
  'push.pending-overdue': 'push',
  'push.blocked': 'push-blocked',
  'release.pending': 'release',
  'chain-head.holding-ready': 'chain-head',
  'capacity.underused': 'capacity',
  'quota.exhausted': 'quota',
  'quota.fallback-active': 'quota',
  'backend.stalled': 'host',
  'progress.idle-with-ready': 'host',
  'host.disk-pressure': 'disk',
  'review-host.drift': 'review-host',
  'provider.sign-in-required': 'sign-in',
  'page-speed.over-limit': 'page-speed',
};

/** The class of an event type; a type this build does not know yet lands in `other`. */
export function attentionClassOf(type: string): AttentionClass {
  return CLASS_OF_TYPE[type] ?? 'other';
}

/** A Human review row of a concept card that waits for its concept review lands in its own group (E3). */
function attentionItemClass(item: OperatorAttentionItem): AttentionClass {
  return item.type === 'human-review.ready' && item.conceptReview ? 'concept-review' : attentionClassOf(item.type);
}

export interface AttentionGroup {
  readonly spec: AttentionClassSpec;
  readonly dismissible: readonly OperatorAttentionItem[];
  readonly items: readonly OperatorAttentionItem[];
}

/**
 * Groups the rows by class in the fixed class order. Every item lands in
 * exactly one group, so the group counts add up to the header count (R3).
 */
export function groupAttention(items: readonly OperatorAttentionItem[]): AttentionGroup[] {
  const byClass = new Map<AttentionClass, OperatorAttentionItem[]>();
  for (const item of items) {
    const key = attentionItemClass(item);
    const bucket = byClass.get(key);
    if (bucket) bucket.push(item);
    else byClass.set(key, [item]);
  }
  return CLASSES.filter(spec => byClass.has(spec.key)).map(spec => ({ spec, items: byClass.get(spec.key)!,
    dismissible: byClass.get(spec.key)!.filter(item => item.canDismiss) }));
}

/** The card a card action opens, when the row names one. */
export function attentionCard(item: OperatorAttentionItem): string | null {
  return item.cardKey ?? (item.cards.length === 1 ? item.cards[0] : null);
}

/**
 * A card row without a card falls back to the Activity feed, and a batch row
 * without a project cannot open a batch gate; both still offer one action.
 */
export function attentionTarget(item: OperatorAttentionItem, spec: AttentionClassSpec): AttentionTarget {
  if (item.type === 'capacity.underused' && attentionCard(item)) return 'card';
  if (item.type === 'installation.credential') return 'credentials';
  if (spec.target === 'card' && !attentionCard(item)) return 'activity';
  if (spec.target === 'batch-gate' && !item.project) return 'activity';
  return spec.target;
}

export function attentionActionLabel(item: OperatorAttentionItem, spec: AttentionClassSpec): string {
  const target = attentionTarget(item, spec);
  if (item.type === 'capacity.underused' && target === 'card') return 'Open blocking card';
  if (target === 'credentials') return 'Open credentials';
  if (target === 'backups') return 'Open operations';
  return target === spec.target ? spec.action : 'Open Activity';
}

/** Compact age of a fact: "just now", "12 min", "3 h", "2 d". */
export function attentionAge(observedAt: string, nowMs: number): string {
  const at = Date.parse(observedAt);
  if (!Number.isFinite(at)) return '';
  const minutes = Math.max(0, Math.floor((nowMs - at) / 60_000));
  if (minutes < 1) return 'just now';
  if (minutes < 60) return `${minutes} min`;
  const hours = Math.floor(minutes / 60);
  if (hours < 48) return `${hours} h`;
  return `${Math.floor(hours / 24)} d`;
}

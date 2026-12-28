// Batch-only model (AGT-4309). Kept out of decision-queue.ts so it ships in the
// deferred decision-batch chunk, not in the initial bundle.

/** Who may answer a previewed member (server `DecisionBatchAuthorities`). */
export type DecisionBatchAuthority = 'routine' | 'approval-sheet' | 'human-only' | 'refused';

/** One frozen member of `POST /api/tasks/batch-move/preview` (AGT-4309). */
export interface DecisionBatchMember {
  jobId: string;
  key: string;
  project: string;
  watchPath: string;
  title: string;
  state: string;
  revision: string;
  decisionKind: string;
  action: string;
  targetState: string;
  refusalSubtype: string;
  authority: DecisionBatchAuthority;
  headline: string;
  proposedReason: string;
  reservation: string | null;
  evidence: string | null;
  correlation: string | null;
}

export interface DecisionBatchPreview {
  checkedAtUtc: string;
  members: DecisionBatchMember[];
}

/** Members that answer alike: same project, decision kind, action, refusal subtype and authority path. */
export interface DecisionBatchGroup {
  key: string;
  project: string;
  decisionKind: string;
  action: string;
  refusalSubtype: string;
  authority: DecisionBatchAuthority;
  headline: string;
  members: DecisionBatchMember[];
}

/** The operator approval sheet (AGT-4018) accepts at most this many items. */
export const APPROVAL_SHEET_LIMIT = 25;

const AUTHORITY_ORDER: Record<DecisionBatchAuthority, number> = {
  routine: 0, 'approval-sheet': 1, 'human-only': 2, refused: 3,
};

export function decisionBatchGroups(members: readonly DecisionBatchMember[]): DecisionBatchGroup[] {
  const groups = new Map<string, DecisionBatchGroup>();
  for (const member of members) {
    const key = JSON.stringify([member.project, member.decisionKind, member.action, member.refusalSubtype, member.authority]);
    const group = groups.get(key) ?? {
      key, project: member.project, decisionKind: member.decisionKind, action: member.action,
      refusalSubtype: member.refusalSubtype, authority: member.authority, headline: member.headline, members: [],
    };
    group.members.push(member);
    groups.set(key, group);
  }
  return [...groups.values()].sort((a, b) =>
    AUTHORITY_ORDER[a.authority] - AUTHORITY_ORDER[b.authority]
    || b.members.length - a.members.length
    || a.key.localeCompare(b.key));
}

/** One selected or deselected member and what actually happened to it. */
export type DecisionBatchOutcome = 'applied' | 'skipped' | 'failed' | 'pending' | 'not-run' | 'deselected';

export const OUTCOME_LABEL: Record<DecisionBatchOutcome, string> = {
  applied: 'Applied', skipped: 'Skipped', failed: 'Refused', pending: 'Waiting', 'not-run': 'Not run', deselected: 'Deselected',
};

export interface DecisionBatchEntry {
  member: DecisionBatchMember;
  selected: boolean;
  reason: string;
}

export interface DecisionBatchJobResult {
  jobId: string;
  status: string;
  message: string | null;
  reason?: string | null;
  correlation?: string | null;
}

export interface DecisionBatchJob {
  id: string;
  status: 'queued' | 'running' | 'completed' | 'failed';
  total: number;
  succeeded: number;
  failed: number;
  skipped?: number;
  results: DecisionBatchJobResult[];
  message: string | null;
}

export interface DecisionBatchRow extends DecisionBatchEntry {
  outcome: DecisionBatchOutcome;
  cause: string | null;
}

/**
 * Pairs every member of a submitted group with its receipt. A job that
 * stopped early reports its untouched members as not run, with the job's
 * own message, so no selected card is left without an outcome.
 */
export function reconcileBatch(entries: readonly DecisionBatchEntry[], job: DecisionBatchJob | null): DecisionBatchRow[] {
  const byJob = new Map((job?.results ?? []).map(result => [result.correlation ?? result.jobId, result]));
  return entries.map(entry => {
    if (!entry.selected) return { ...entry, outcome: 'deselected', cause: 'Deselected before submission.' };
    const result = byJob.get(entry.member.correlation ?? entry.member.jobId) ?? byJob.get(entry.member.jobId);
    if (result) {
      const outcome: DecisionBatchOutcome = result.status === 'moved' ? 'applied'
        : result.status === 'skipped' ? 'skipped' : 'failed';
      return { ...entry, outcome, cause: result.message || (outcome === 'applied' ? null : result.status) };
    }
    if (job && (job.status === 'completed' || job.status === 'failed')) {
      return { ...entry, outcome: 'not-run', cause: job.message || 'The batch ended before this card ran.' };
    }
    return { ...entry, outcome: 'pending', cause: null };
  });
}

export function batchTotals(rows: readonly DecisionBatchRow[]): Record<DecisionBatchOutcome, number> {
  const totals: Record<DecisionBatchOutcome, number> = { applied: 0, skipped: 0, failed: 0, pending: 0, 'not-run': 0, deselected: 0 };
  for (const row of rows) totals[row.outcome]++;
  return totals;
}

import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { teamHref } from '../../../../core/navigation/studio-route';
import type { TaskSkillCandidate, TaskSkillReceipt } from '../../../../models/task-core.model';

/** One candidate of a receipt as the panel shows it. */
interface SkillReceiptEntry {
  skillId: string;
  version: string | null;
  digest: string | null;
  shortDigest: string | null;
  tokenCount: number | null;
  delivered: boolean;
  tone: StatusTone;
  label: string;
  detail: string;
  href: string;
}

interface SkillReceiptRevision {
  revision: number;
  file: string;
  writtenUtc: string;
  title: string;
  entries: SkillReceiptEntry[];
}

export interface SkillReceiptAttempt {
  attempt: number;
  attemptId: string;
  mode: string;
  roleId: string;
  revisions: SkillReceiptRevision[];
}

/** Receipt reasons from docs/system/contracts/role-skills.md. */
const REASONS: Readonly<Record<string, { tone: StatusTone; label: string; detail: string }>> = {
  included: { tone: 'success', label: 'Included', detail: 'Delivered with the prompt: its mode and a trigger path matched.' },
  extension: { tone: 'info', label: 'Extension', detail: 'Added by the delivery check: the diff touched a trigger path the prompt did not name.' },
  'required-by': { tone: 'success', label: 'Required', detail: 'Delivered with the prompt: an included skill requires it.' },
  'excluded-trigger': { tone: 'neutral', label: 'Omitted · no trigger path', detail: 'No path of the card matched a trigger of this skill.' },
  'excluded-mode': { tone: 'neutral', label: 'Omitted · other mode', detail: 'This skill does not load in the mode of the run.' },
  'excluded-dependency': { tone: 'neutral', label: 'Omitted · not required', detail: 'Another skill can require it, but no delivered skill did.' },
  'not-in-role': { tone: 'neutral', label: 'Omitted · not in role', detail: 'The role does not declare this skill, or the skill does not list the role.' },
  'omitted-budget': { tone: 'warning', label: 'Omitted · over budget', detail: 'Delivering it would exceed the 6,000 estimated-token skill allowance.' },
  'source-missing': { tone: 'danger', label: 'Omitted · source missing', detail: 'The installation has no valid package text for this skill.' },
};

function presentation(reason: string): { tone: StatusTone; label: string; detail: string } {
  return REASONS[reason] ?? { tone: 'neutral', label: `Omitted · ${reason}`, detail: `Recorded reason: ${reason}.` };
}

/** The Skill library detail of one skill (AGT-5262). */
function skillLibraryHref(skillId: string, currentHash = ''): string {
  return teamHref({ kind: 'team', teamMemberId: 'skills', skillId }, currentHash);
}

function entry(candidate: TaskSkillCandidate, currentHash: string): SkillReceiptEntry {
  const delivered = candidate.reason === 'included' || candidate.reason === 'extension' || candidate.reason === 'required-by';
  return {
    skillId: candidate.skillId,
    version: candidate.version,
    digest: candidate.contentDigest,
    shortDigest: candidate.contentDigest?.slice(0, 12) ?? null,
    tokenCount: candidate.tokenCount,
    delivered,
    ...presentation(candidate.reason),
    href: skillLibraryHref(candidate.skillId, currentHash),
  };
}

/**
 * Groups the receipts the route already orders by attempt and revision. Within a
 * revision, delivered skills come first; each group keeps the receipt's order.
 */
export function groupSkillReceipts(receipts: readonly TaskSkillReceipt[], currentHash = ''): SkillReceiptAttempt[] {
  const attempts: SkillReceiptAttempt[] = [];
  for (const { attempt, file, writtenUtc, receipt } of receipts) {
    let group = attempts.find(candidate => candidate.attemptId === receipt.attemptId);
    if (!group) {
      group = { attempt, attemptId: receipt.attemptId, mode: receipt.mode, roleId: receipt.roleId, revisions: [] };
      attempts.push(group);
    }
    const entries = receipt.candidates.map(candidate => entry(candidate, currentHash));
    group.revisions.push({
      revision: receipt.revision,
      file,
      writtenUtc,
      title: receipt.revision === 1 ? 'Revision 1 · selection at launch' : `Revision ${receipt.revision} · delivery check`,
      entries: [...entries.filter(item => item.delivered), ...entries.filter(item => !item.delivered)],
    });
  }
  return attempts;
}

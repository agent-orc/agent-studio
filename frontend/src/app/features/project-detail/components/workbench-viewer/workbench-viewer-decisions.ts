import type { WorkbenchDecisionResponse, WorkbenchDocument } from '../../../../models/project-docs.model';
import { discoverWorkbenchDecisionMarkup, normalizeWorkbenchDecisionResponses } from '../../../../services/workbench-decision-markup.util';
import { carryRecordedSelections } from '../workbench-decision-panel/workbench-decision-panel.util';

/**
 * The responses the Dossier opens with. A landed revision shows the owner's
 * recorded selections from the rework receipt, not the authored defaults
 * (AGT-3703); otherwise the receipt, then the browser draft, then the saved
 * answers, then the markup.
 */
export function initialDecisionResponses(
  document: WorkbenchDocument,
  saved: readonly WorkbenchDecisionResponse[] | null,
): WorkbenchDecisionResponse[] {
  const discovered = discoverWorkbenchDecisionMarkup(document.html);
  const decision = document.workbench.decision;
  if (reworkRevisionSettled(document))
    return carryRecordedSelections(decision?.responses ?? document.workbench.recordedResponses,
      discovered.points, discovered.responses);
  const restored = saved ? normalizeWorkbenchDecisionResponses(saved, discovered.points) : null;
  // A saved answer set discards the draft, so a draft is newer than the saved answers (AGT-3875).
  const recorded = document.workbench.recordedResponses?.length ? document.workbench.recordedResponses : null;
  return decision?.responses ?? restored ?? recorded ?? discovered.responses;
}

function reworkRevisionLanded(document: WorkbenchDocument): boolean {
  const decision = document.workbench.decision;
  return decision?.outcome === 'rework'
    && Boolean(decision.sourceEntryFingerprint)
    && Boolean(document.entryFingerprint)
    && decision.sourceEntryFingerprint !== document.entryFingerprint;
}

export function reworkRevisionSettled(document: WorkbenchDocument): boolean {
  return reworkRevisionLanded(document)
    || document.revisionRound?.status === 'updated'
    || document.revisionRound?.status === 'unchanged'
    || document.revisionRound?.status === 'failed';
}


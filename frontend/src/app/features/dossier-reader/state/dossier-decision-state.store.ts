import { Injectable, inject } from '@angular/core';
import type { Observable } from 'rxjs';
import type { WorkbenchDecisionResponse, WorkbenchDecisionResult, WorkbenchDocument } from '../../../models/project-docs.model';
import { WorkbenchDecisionStore } from '../../../services/workbench-decision.store';
import { normalizeWorkbenchDecisionResponses, discoverWorkbenchDecisionMarkup } from '../../../services/workbench-decision-markup.util';
import {
  confirmationResponses, decisionStates, withChoice, type DecisionState,
} from '../models/decision-state.model';
import { WorkbenchDecisionDraftStore } from './workbench-decision-draft.store';

/**
 * UI-1 (UI-D2): the one decision state API of a Dossier. The report frame, the
 * decision rail and Documents read the same states; an own choice lives in the
 * browser draft of the Dossier (`WorkbenchDecisionDraftStore`) until it is
 * confirmed, and a confirmation records it in the Dossier through the workbench
 * prepare and confirm routes. Reads are signal-backed, so a `computed` over
 * `states(...)` follows every change from either surface.
 */
@Injectable({ providedIn: 'root' })
export class DossierDecisionStateStore {
  private readonly drafts = inject(WorkbenchDecisionDraftStore);
  private readonly decisions = inject(WorkbenchDecisionStore);

  states(projectName: string, document: WorkbenchDocument): DecisionState[] {
    const draft = this.drafts.draft(projectName, document.workbench.id);
    if (!draft) return decisionStates(document);
    const extra = Array.isArray(draft.extraResponses) ? draft.extraResponses : [];
    return decisionStates(document, [...draft.responses, ...extra]);
  }

  /** Marks a choice for one question; it stays `marked` until confirmed. */
  mark(projectName: string, document: WorkbenchDocument, questionId: string, optionIds: readonly string[]): void {
    this.save(projectName, document, withChoice(this.states(projectName, document), questionId, { optionIds }));
  }

  note(projectName: string, document: WorkbenchDocument, questionId: string, note: string): void {
    this.save(projectName, document, withChoice(this.states(projectName, document), questionId, { note }));
  }

  /**
   * Takes the answer set the report frame published. The frame is untrusted, so
   * only a set that matches the inline markup exactly is accepted.
   */
  fromReport(projectName: string, document: WorkbenchDocument, value: unknown): WorkbenchDecisionResponse[] | null {
    const points = discoverWorkbenchDecisionMarkup(document.workbench.entryFormat === 'markdown' ? '' : document.html).points;
    const responses = normalizeWorkbenchDecisionResponses(value, points);
    if (!responses) return null;
    const inline = new Set(points.map(point => point.id));
    const extra = this.states(projectName, document).filter(item => !inline.has(item.questionId)).map(item => ({
      decisionId: item.questionId, kind: item.kind, selectedOptionIds: [...item.choice], comment: item.note,
    }));
    this.drafts.saveResponses(projectName, document.workbench.id, responses, extra);
    return responses;
  }

  /** Records the shown choices of the given questions in the Dossier, keeping every earlier confirmation. */
  confirm(projectName: string, document: WorkbenchDocument, questionIds: readonly string[],
    actor: string): Observable<WorkbenchDecisionResult> {
    return this.decisions.recordChoices(projectName, document.workbench.id, {
      operationId: operationId(),
      outcome: 'record-only',
      expectedRevision: document.revision,
      expectedFingerprint: document.fingerprint,
      actor,
      archiveReason: null,
      task: null,
      responses: confirmationResponses(this.states(projectName, document), questionIds),
    });
  }

  private save(projectName: string, document: WorkbenchDocument, responses: WorkbenchDecisionResponse[]): void {
    const inline = new Set(this.states(projectName, document).filter(item => item.inline).map(item => item.questionId));
    this.drafts.saveResponses(projectName, document.workbench.id,
      responses.filter(response => inline.has(response.decisionId)),
      responses.filter(response => !inline.has(response.decisionId)));
  }
}

function operationId(): string {
  const random = globalThis.crypto?.randomUUID?.() ?? `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
  return `dossier-decision-${random}`;
}

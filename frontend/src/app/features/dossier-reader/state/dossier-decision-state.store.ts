import { Injectable, inject } from '@angular/core';
import { tap, type Observable } from 'rxjs';
import type { WorkbenchDecisionResponse, WorkbenchDecisionResult, WorkbenchDocument } from '../../../models/project-docs.model';
import { WorkbenchDecisionStore } from '../../../services/workbench-decision.store';
import { normalizeWorkbenchDecisionResponses, discoverWorkbenchDecisionMarkup } from '../../../services/workbench-decision-markup.util';
import {
  addedNoteResponses, confirmationResponses, decisionStates, withChoice, type DecisionState,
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
    const published = normalizeWorkbenchDecisionResponses(value, points);
    if (!published) return null;
    const shown = new Map(this.states(projectName, document).map(item => [item.questionId, item]));
    const responses = published.map((response, index) => {
      const item = shown.get(response.decisionId);
      const recorded = item?.confirmedNote;
      // A question without a comment field in the report reports none, and the recorded text cannot be edited there.
      const keeps = response.comment === null && points[index].commentLabel === null
        || recorded && response.comment !== recorded && !response.comment?.startsWith(`${recorded}\n`);
      return item && keeps ? { ...response, comment: item.note } : response;
    });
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
    return this.record(projectName, document, confirmationResponses(this.states(projectName, document), questionIds), questionIds, actor);
  }

  /** Records one more paragraph below the comment of a confirmed answer; the server adds the name and the time. */
  addNote(projectName: string, document: WorkbenchDocument, questionId: string, text: string,
    actor: string): Observable<WorkbenchDecisionResult> {
    return this.record(projectName, document, addedNoteResponses(this.states(projectName, document), questionId, text), [questionId], actor);
  }

  private record(projectName: string, document: WorkbenchDocument, responses: WorkbenchDecisionResponse[],
    questionIds: readonly string[], actor: string): Observable<WorkbenchDecisionResult> {
    return this.decisions.recordChoices(projectName, document.workbench.id, {
      operationId: operationId(),
      outcome: 'record-only',
      expectedRevision: document.revision,
      expectedFingerprint: document.fingerprint,
      actor,
      archiveReason: null,
      task: null,
      responses,
    }).pipe(tap(result => this.settle(projectName, document.workbench.id, questionIds, result.responses ?? [])));
  }

  /** The draft takes over what was recorded, so no surface shows a recorded answer as unsaved. */
  private settle(projectName: string, id: string, questionIds: readonly string[], recorded: readonly WorkbenchDecisionResponse[]): void {
    const draft = this.drafts.draft(projectName, id);
    if (!draft) return;
    const settled = (response: WorkbenchDecisionResponse) => questionIds.includes(response.decisionId)
      ? recorded.find(candidate => candidate.decisionId === response.decisionId) ?? response : response;
    this.drafts.saveResponses(projectName, id, draft.responses.map(settled), (draft.extraResponses ?? []).map(settled));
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

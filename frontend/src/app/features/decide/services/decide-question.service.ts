import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import type { PrepareWorkbenchDecisionRequest, WorkbenchDecisionResult } from '../../../models/project-docs.model';
import { AuthSessionState } from '../../../services/auth.service';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { ProjectDocsService } from '../../../services/project-docs.service';
import { connectionLost } from '../../../services/server-connection.service';
import { needsStepUp, refusedStepUp } from '../../../services/step-up-error';
import { TaskService } from '../../../services/task.service';
import { WorkbenchDecisionStore } from '../../../services/workbench-decision.store';
import { approvalIdFromOccurrence, type OperatorApproval } from '../../access';
import {
  DecisionActionService, decisionTaskLink, evidenceValue, staleDecision, type DecisionDetail, type DecisionDetailQuery,
} from '../../operator-attention';
import { decideEffect, type DecideEffect } from '../models/decide-effect';
import type { DecideItem } from '../models/decide-item';
import {
  OWN_INSTRUCTION, approvalQuestion, deliveryAcceptance, detailQuestion, memberQuestion, recordQuestion,
  type DecideMemberItem, type DecideQuestion, type DecideRecord, type DecideReply,
} from '../models/decide-question';

/** What the server made of an answer. */
export type DecideOutcome =
  /** A decision of a document brings the result of its confirmation. */
  | { readonly kind: 'sent'; readonly result?: WorkbenchDecisionResult }
  /** The question changed since the person read it; nothing was sent or recorded. */
  | { readonly kind: 'changed' }
  /** The answer needs a second factor given for exactly this request. */
  | { readonly kind: 'step-up'; readonly target: StepUpTarget }
  | { readonly kind: 'failed'; readonly message: string };

const DETAIL = '/api/operator/attention/detail';
const APPROVALS = '/api/auth/iam/operator-approvals';
const FAILED = 'Your answer was not saved. Please try again.';
/** Identifiers a server message may carry and the phone does not show. */
const MACHINE_TEXT = /\brun_\w+|\b(?=[0-9a-f]*\d)(?=[0-9a-f]*[a-f])[0-9a-f]{7,64}\b|^[a-z0-9]+(-[a-z0-9]+)+$/i;

function recordUrl(item: DecideItem): string {
  return '/api/decision-records/' + encodeURIComponent(item.subjectKey);
}

function memberItemUrl(item: DecideItem): string {
  return `/api/workspaces/${encodeURIComponent(item.member!.workspaceId)}/team-members/items/${encodeURIComponent(item.subjectKey)}`;
}

function operationKey(): string {
  // `randomUUID` exists only on a secure origin.
  return 'phone-' + (globalThis.crypto?.randomUUID?.() ?? `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`);
}

function keyId(question: DecideQuestion, reply: DecideReply): string {
  return JSON.stringify([question.item.occurrenceId, question.detail?.revision, reply]);
}

function failureText(error: unknown): string {
  if (connectionLost(error)) return 'There is no connection. Your answer was not confirmed.';
  const body = error instanceof HttpErrorResponse ? error.error : error;
  const message = typeof body?.message === 'string' ? body.message.trim() : '';
  if (message && message.length <= 200 && !MACHINE_TEXT.test(message)) return message;
  return error instanceof HttpErrorResponse && error.status === 403 ? 'You do not have the right to answer this.' : FAILED;
}

/** Reads one waiting question and sends its answer through the calls the desktop uses. */
@Injectable({ providedIn: 'root' })
export class DecideQuestionService {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly dossiers = inject(WorkbenchDecisionStore);
  private readonly deliveries = inject(DecisionActionService);
  private readonly docs = inject(ProjectDocsService);
  private readonly session = inject(AuthSessionState);
  /** One key per answer: a repeat after a lost connection is the same request for the server. */
  private readonly keys = new Map<string, string>();

  /** The question behind an item, or null when it does not wait any more. */
  async load(item: DecideItem): Promise<DecideQuestion | null> {
    try {
      if (item.subjectKind === 'record') return recordQuestion(item, await firstValueFrom(this.http.get<DecideRecord>(recordUrl(item))));
      if (item.subjectKind === 'team-member-item') return memberQuestion(item, await this.memberItem(item));
      const detail = await this.read(item);
      if (detail.dueState === 'decided') return null;
      const question = detailQuestion(item, detail);
      return approvalIdFromOccurrence(item.occurrenceId) ? await this.approval(question) : question;
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse && error.status === 404) return null;
      throw error;
    }
  }

  /** The key of an answer that is on its way or was lost, else a new one. */
  keyOf(question: DecideQuestion, reply: DecideReply): string {
    return this.keys.get(keyId(question, reply)) ?? operationKey();
  }

  async send(question: DecideQuestion, reply: DecideReply, key = this.keyOf(question, reply)): Promise<DecideOutcome> {
    const id = keyId(question, reply);
    this.keys.set(id, key);
    try {
      const result = await this.deliver(question, reply, key);
      this.keys.delete(id);
      return result ? { kind: 'sent', result } : { kind: 'sent' };
    } catch (error: unknown) {
      // The server answered, so the next attempt is a new request. A second factor admits only the unchanged one.
      if (!connectionLost(error) && !needsStepUp(error)) this.keys.delete(id);
      const label = question.options.find(option => option.id === reply.optionIds[0])?.label ?? reply.optionIds[0];
      const target = refusedStepUp(error, question.kind === 'approval' ? STEP_UP_ACTIONS.operatorApprovalDecide : STEP_UP_ACTIONS.teamMemberChange,
        `You confirm the answer “${label}” to “${question.title}”.`);
      if (target) return { kind: 'step-up', target };
      return this.changed(question, error) ? { kind: 'changed' } : { kind: 'failed', message: failureText(error) };
    }
  }

  /** What a sent answer sets in motion. A part that cannot be read is left out. */
  async effect(question: DecideQuestion, reply: DecideReply, result?: WorkbenchDecisionResult): Promise<DecideEffect> {
    const { detail, item } = question;
    if (question.kind === 'card') return decideEffect(question, reply, { settled: await this.read(item).catch(() => null) });
    if (question.kind !== 'dossier') return decideEffect(question, reply);
    const document = await firstValueFrom(this.docs.getWorkbench(detail!.project!, detail!.subjectKey), { defaultValue: null }).catch(() => null);
    const entry = document?.workbench.decisionEntries?.find(row => row.decisionId === detail!.decisionId || row.id === detail!.decisionId);
    return decideEffect(question, reply, { starts: result?.cardStarts, entry });
  }

  /**
   * "Change the answer": the question to answer again, or null when it waits in the list again.
   * A decision card opens again first; a document takes the next answer in place of the recorded one.
   */
  async change(question: DecideQuestion, result?: WorkbenchDecisionResult): Promise<DecideQuestion | null> {
    if (question.kind === 'dossier' && result) return { ...question, again: true, detail: { ...question.detail!,
      dossierRevision: result.revision, dossierFingerprint: result.fingerprint, dossierResponses: result.responses } };
    const task = decisionTaskLink(question.detail!.owner);
    if (!task) throw new Error('The question has no card.');
    await firstValueFrom(this.tasks.reopenDecision(task.id, 'The answer is changed in the phone view.', undefined, task.project));
    return null;
  }

  private async deliver(question: DecideQuestion, reply: DecideReply, key: string): Promise<WorkbenchDecisionResult | void> {
    const { item, detail } = question;
    const [choice] = reply.optionIds;
    switch (question.kind) {
      case 'card': return this.decideCard(detail!, reply.ownAnswer ? null : choice, this.reason(question, reply));
      case 'dossier': return this.decideDossier(question, reply, key);
      case 'delivery': return this.review(question, reply, key);
      case 'stuck': return this.instruct(question, reply);
      case 'approval':
        await firstValueFrom(this.http.post(`${APPROVALS}/${encodeURIComponent(approvalIdFromOccurrence(item.occurrenceId)!)}/${choice}`,
          reply.comment ? { note: reply.comment } : {}));
        return;
      case 'hire':
        await firstValueFrom(this.http.post(recordUrl(item) + '/approve-team-hire', reply.comment ? { reason: reply.comment } : null));
        return;
      case 'revert':
        await firstValueFrom(this.http.post(recordUrl(item) + '/revert', { choice, reason: reply.comment || null }));
        return;
      case 'experiment':
        await firstValueFrom(this.http.post('/api/operator/attention/sub-app-review', {
          occurrenceId: item.occurrenceId, choice, comment: reply.comment ?? null,
        }));
        return;
      case 'member': return this.answerMember(question, choice, reply.comment);
      default: throw { message: 'Answer this question in the full Studio.' };
    }
  }

  private async decideCard(detail: DecisionDetail, choice: string | null, reason: string): Promise<void> {
    const task = decisionTaskLink(detail.owner);
    if (!task) throw { message: FAILED };
    const result = await firstValueFrom(this.tasks.decideCard(task.id, choice, reason, undefined,
      { project: task.project, revision: detail.cardRevision! }));
    if (result.decision?.status !== 'decided' || (choice === null ? !result.decision.ownAnswer : result.decision.chosenOptionId !== choice)) throw { message: FAILED };
  }

  private async decideDossier(question: DecideQuestion, reply: DecideReply, key: string): Promise<WorkbenchDecisionResult> {
    const detail = question.detail!;
    const request: PrepareWorkbenchDecisionRequest = {
      operationId: key, outcome: 'record-only', archiveReason: null, task: null,
      expectedRevision: detail.dossierRevision ?? null, expectedFingerprint: detail.dossierFingerprint ?? null,
      actor: this.session.status()?.user?.displayName ?? 'Operator',
      responses: [
        ...(detail.dossierResponses ?? []).filter(response => response.decisionId !== detail.decisionId),
        { decisionId: detail.decisionId!, kind: detail.decisionKind!, selectedOptionIds: reply.ownAnswer ? [] : [...reply.optionIds],
          comment: reply.ownAnswer ? reply.instruction : this.documentComment(detail, reply), ...(reply.ownAnswer ? { ownAnswer: true } : {}) },
      ],
    };
    const prepared = await firstValueFrom(this.dossiers.prepare(detail.project!, detail.subjectKey, request));
    if (!prepared.success) throw prepared;
    const result = await firstValueFrom(this.dossiers.confirm(detail.project!, detail.subjectKey,
      { ...request, expectedRevision: prepared.revision, expectedFingerprint: prepared.fingerprint, confirmed: true }));
    if (!result.success) throw result;
    const recorded = result.responses.find(response => response.decisionId === detail.decisionId);
    const taken = reply.ownAnswer ? recorded?.ownAnswer : reply.optionIds.every(id => recorded?.selectedOptionIds.includes(id));
    if (result.decisionStage !== 'succeeded' || !taken) throw { message: FAILED };
    return result;
  }

  /** The server only extends the comment of a recorded option, so a changed answer adds a paragraph to it. */
  private documentComment(detail: DecisionDetail, reply: DecideReply): string | null {
    const comment = reply.comment?.trim() || null;
    const recorded = detail.dossierResponses?.find(response => response.decisionId === detail.decisionId);
    const earlier = recorded && !recorded.ownAnswer && recorded.selectedOptionIds.length > 0 ? recorded.comment?.trim() : null;
    return comment && earlier && comment !== earlier ? `${earlier}\n\n${comment}` : comment;
  }

  private async review(question: DecideQuestion, reply: DecideReply, key: string): Promise<void> {
    const detail = question.detail!;
    const sendBack = reply.optionIds[0] === 'send-back';
    const receipt = await firstValueFrom(this.deliveries.submit(detail, sendBack ? 'send-back' : deliveryAcceptance(question.item, detail) ?? 'accept', {
      occurrenceId: detail.occurrenceId, revision: detail.revision, idempotencyKey: key,
      reason: this.reason(question, reply), ...(sendBack ? { instruction: reply.instruction } : {}),
    }));
    if (receipt?.status === 'applied') return;
    throw receipt?.status === 'pending-approval'
      ? { message: 'This answer waits for an approval in the full Studio.' } : receipt?.failure ?? { message: FAILED };
  }

  /** The next round starts with the instruction. The call has no revision, so the question is read again first. */
  private async instruct(question: DecideQuestion, reply: DecideReply): Promise<void> {
    const task = decisionTaskLink(question.detail!.owner);
    if (!task) throw { message: FAILED };
    await this.read(question.item, question.detail!.revision);
    const choice = question.options.find(option => option.id === reply.optionIds[0] && option.id !== OWN_INSTRUCTION);
    const prompt = choice
      ? [`The owner decided: ${choice.label}`, `Question: ${question.title}`, choice.text, reply.comment && `Comment of the owner: ${reply.comment}`].filter(Boolean).join('\n\n')
      : reply.instruction;
    await firstValueFrom(this.tasks.continueJob(task.id, prompt, undefined, undefined, undefined, undefined, 'steer',
      undefined, undefined, undefined, task.project));
  }

  /** The call has no revision, so the item is read again first: the member may have written it anew. */
  private async answerMember(question: DecideQuestion, choice: string, comment?: string): Promise<void> {
    const { item } = question;
    const chosenOption = question.options.find(option => option.id === choice)!.label;
    const now = await this.memberItem(item);
    // The answer before a lost connection arrived.
    if (now.state === 'accepted' && now.decisionOutcome?.chosenOption === chosenOption) return;
    const current = memberQuestion(item, now);
    const said = ({ title, text, options }: DecideQuestion) => JSON.stringify([title, text, options]);
    if (!current || said(current) !== said(question)) throw new HttpErrorResponse({ status: 409, url: memberItemUrl(item) });
    const saved = await firstValueFrom(this.http.post<DecideMemberItem>(memberItemUrl(item) + '/decision',
      { chosenOption, ...(comment ? { reason: comment } : {}) }));
    if (saved.decisionOutcome?.chosenOption !== chosenOption) throw { message: FAILED };
  }

  private memberItem(item: DecideItem): Promise<DecideMemberItem> {
    return firstValueFrom(this.http.get<DecideMemberItem>(memberItemUrl(item)));
  }

  private read(item: DecideItem, revision?: string): Promise<DecisionDetail> {
    const query: DecisionDetailQuery & { view: 'brief'; revision?: string } = {
      occurrenceId: item.occurrenceId, subjectKind: item.subjectKind as DecisionDetailQuery['subjectKind'], subjectKey: item.subjectKey,
      project: item.project ?? null, ...(item.decisionId ? { decisionId: item.decisionId } : {}), ...(revision ? { revision } : {}), view: 'brief',
    };
    return firstValueFrom(this.http.post<DecisionDetail>(DETAIL, query));
  }

  private async approval(question: DecideQuestion): Promise<DecideQuestion | null> {
    if (!question.detail?.personStep?.canAct) return approvalQuestion(question, null);
    const id = approvalIdFromOccurrence(question.item.occurrenceId);
    const approval = (await firstValueFrom(this.http.get<OperatorApproval[]>(APPROVALS))).find(entry => entry.id === id);
    return approval?.state === 'pending' ? approvalQuestion(question, approval) : null;
  }

  private reason(question: DecideQuestion, reply: DecideReply): string {
    const words = reply.instruction || reply.comment?.trim();
    if (words) return words.slice(0, 4000);
    const advice = question.detail ? evidenceValue(question.detail.recommendation) : null;
    const followed = reply.optionIds.length === 1 && advice?.optionId === reply.optionIds[0];
    return followed ? ('Followed the recommendation. ' + (evidenceValue(advice!.reason) ?? '')).trim().slice(0, 4000)
      : ['Chosen in the phone view.', question.item.ownerReason?.sentence].filter(Boolean).join(' ');
  }

  private changed(question: DecideQuestion, error: unknown): boolean {
    if (staleDecision(error)) return true;
    if (!(error instanceof HttpErrorResponse)) return false;
    // An item that does not wait any more reads 404. The routes of an approval, a team
    // question and a question of a member have no revision: a conflict there means somebody else answered.
    return error.status === 404 || error.status === 409 && ['approval', 'hire', 'revert', 'member', 'experiment'].includes(question.kind);
  }
}

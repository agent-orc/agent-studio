import { JsonPipe } from '@angular/common';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { refusedStepUp } from '../../../../services/step-up-error';
import { MemberPresentationChangesComponent } from '../../../member-presentation';
import { ChangePreviewComponent, changePreviewHeaders } from '../../../change-impact';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TaskService } from '../../../../services/task.service';
import type { ChatActionProposal, ChatDecision, OrchestratorChatTurn } from '../../models/orchestrator.model';
import { contextSourceId, type OrchestratorContextSourceOption } from '../../models/orchestrator-context-source.model';
import type { WatchPathEntry } from '../../../../models/task.model';
import { OrchestratorChatDocumentDraftComponent, type ChatDocumentDraftState } from '../orchestrator-chat-document-draft/orchestrator-chat-document-draft.component';

type ProposalDecision = 'approve' | 'reject' | 'undo';

const KIND_TITLES: Readonly<Record<string, string>> = {
  'card.create': 'Create card',
  'card.move': 'Move card',
  'card.continue': 'Continue card',
  'dossier.document': 'Mark Dossier documented',
  'document.create': 'Create document',
  'document.publish': 'Publish document',
  'document.move': 'Move document',
  'goal.set': 'Edit goal',
  'member.model.set': 'Change member model',
  'member.presentation.set': 'Change own look and voice',
  'agent-rule.set': 'Edit agent rule',
  'team.edit': 'Edit team',
};

/** The context chip of a document a chat created (CH-8): the same `page:` reference as the picker's documents. */
function documentContextSource(proposal: ChatActionProposal, label: string): OrchestratorContextSourceOption | null {
  if (!proposal.resultPath) return null;
  const reference = { kind: 'page' as const, reference: `page:${proposal.project}/${proposal.resultPath}`, projectId: proposal.project };
  return {
    id: contextSourceId(reference),
    category: 'wiki',
    ...(proposal.resultKey ? { key: proposal.resultKey } : {}),
    label,
    detail: `Document · ${proposal.resultPath}`,
    estimateTokens: 1_200,
    reference,
  };
}

/**
 * Where each document a chat created stands, by document id: published once
 * an executed `document.publish` names it, publishing while one waits for
 * Approve, otherwise still a Draft.
 */
export function chatDocumentStates(turns: readonly OrchestratorChatTurn[]): ReadonlyMap<string, ChatDocumentDraftState> {
  const states = new Map<string, ChatDocumentDraftState>();
  const all = turns.flatMap(turn => turn.proposals ?? []);
  for (const proposal of all) {
    if (proposal.kind !== 'document.publish') continue;
    const created = all.find(item => item.kind === 'document.create' && item.resultId
      && [item.resultId, item.resultKey].includes(String(proposal.args?.['document'] ?? proposal.resultId ?? '')));
    const id = proposal.resultId ?? created?.resultId;
    if (!id) continue;
    if (proposal.status === 'executed') states.set(id, 'published');
    else if ((proposal.status === 'proposed' || proposal.status === 'approved') && states.get(id) !== 'published')
      states.set(id, 'publishing');
  }
  return states;
}

/**
 * Pick the proposals worth showing: every proposal of the latest reply that
 * carries any, plus earlier proposals still waiting for a decision.
 */
export function visibleChatProposals(turns: readonly OrchestratorChatTurn[]): ChatActionProposal[] {
  const withProposals = turns.filter(turn => turn.role === 'orchestrator' && (turn.proposals?.length ?? 0) > 0);
  const latest = withProposals.at(-1);
  if (!latest) return [];
  const waiting = withProposals.slice(0, -1)
    .flatMap(turn => turn.proposals ?? [])
    .filter(proposal => proposal.status === 'proposed' || proposal.status === 'approved');
  return [...waiting, ...(latest.proposals ?? [])];
}

/**
 * Chat action proposals of the side sheet (CH-7, decisions CH-D2 and CH-D3
 * option A). A `card.create` into Backlog and a `document.create` are drafts:
 * one click creates them and offers Undo; a created document opens inline
 * as a Draft with Open in tab and Publish (CH-8). Every other proposal is an approval block that states the
 * effect and runs only after Approve. The Studio executes the action through
 * the board's own route as the person who clicked.
 */
@Component({
  selector: 'app-orchestrator-chat-proposals',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent, OrchestratorChatDocumentDraftComponent, ChangePreviewComponent, MemberPresentationChangesComponent, OwnerStepUpComponent, JsonPipe],
  templateUrl: './orchestrator-chat-proposals.component.html',
  styleUrl: './orchestrator-chat-proposals.component.scss',
})
export class OrchestratorChatProposalsComponent {
  private readonly tasks = inject(TaskService);
  private readonly http = inject(HttpClient);

  readonly turns = input.required<readonly OrchestratorChatTurn[]>();
  readonly contextKey = input.required<string | null>();
  /** Resolves the card an executed proposal touched to its project's watch path. */
  readonly watchPaths = input<readonly WatchPathEntry[]>([]);
  /** Emitted after a decision settled, so the host reads the transcript again. */
  readonly changed = output<void>();
  /** Emitted with the card an executed proposal created, moved or continued, for the host's detail panel. */
  readonly openCard = output<{ jobId: string; watchPath: string }>();
  /** The composer's explicit context chips, so a Draft already attached says so. */
  readonly contextSources = input<readonly OrchestratorContextSourceOption[]>([]);
  /** Emitted with a chat-created document to attach as an explicit context chip (CH-8). */
  readonly addContext = output<OrchestratorContextSourceOption>();

  readonly proposals = computed(() => visibleChatProposals(this.turns()));
  readonly decisions = computed(() => Array.from(new Map(
    this.turns().flatMap(turn => (turn.decisions ?? []).map(decision => [decision.id, decision] as const)),
  ).values()));
  readonly documentStates = computed(() => chatDocumentStates(this.turns()));
  /** Proposal id with a request in flight. */
  readonly busy = signal<string | null>(null);
  /** Last refusal per proposal id, shown until the next decision. */
  readonly errors = signal<Readonly<Record<string, string>>>({});
  /** The proposal whose approval waits for its second factor. */
  readonly verifying = signal<{ id: string; target: StepUpTarget } | null>(null);

  title(proposal: ChatActionProposal): string {
    return KIND_TITLES[proposal.kind] ?? (proposal.kind || 'Action');
  }

  draftTitle(proposal: ChatActionProposal): string {
    const title = proposal.args?.['title'];
    return typeof title === 'string' && title.trim() ? title.trim() : proposal.effect;
  }

  isDraft(proposal: ChatActionProposal): boolean {
    return !proposal.requiresApproval;
  }

  /** The one-click label of a Draft proposal. */
  draftAction(proposal: ChatActionProposal): string {
    return proposal.kind === 'document.create' ? 'Create draft' : 'Create card';
  }

  /** An executed, not undone `document.create`: its Draft opens inline. */
  showsDocument(proposal: ChatActionProposal): boolean {
    return proposal.kind === 'document.create' && proposal.status === 'executed' && !proposal.undoneAt
      && !!proposal.resultId && !!proposal.resultPath;
  }

  documentState(proposal: ChatActionProposal): ChatDocumentDraftState {
    return (proposal.resultId && this.documentStates().get(proposal.resultId)) || 'draft';
  }

  documentInContext(proposal: ChatActionProposal): boolean {
    const source = documentContextSource(proposal, this.draftTitle(proposal));
    return !!source && this.contextSources().some(item => item.id === source.id);
  }

  attachDocument(proposal: ChatActionProposal): void {
    const source = documentContextSource(proposal, this.draftTitle(proposal));
    if (source) this.addContext.emit(source);
  }

  /**
   * Publish on an inline Draft asks first: it stores a `document.publish`
   * proposal on the same reply, and the approval block runs it.
   */
  requestPublish(proposal: ChatActionProposal): void {
    const contextKey = this.contextKey();
    const document = proposal.resultId;
    if (!contextKey || !document || this.busy()) return;
    this.busy.set(proposal.id);
    this.clearError(proposal.id);
    this.tasks.proposeChatDocumentPublish(contextKey, proposal.turnId, document).subscribe({
      next: () => {
        this.busy.set(null);
        this.changed.emit();
      },
      error: (err) => this.fail(proposal.id, err),
    });
  }

  statusLabel(proposal: ChatActionProposal): string {
    if (proposal.undoneAt) return 'Undone';
    switch (proposal.status) {
      case 'proposed':
        return proposal.impactPreview ? 'Proposed' : proposal.requiresApproval ? 'Needs approval' : 'Draft';
      case 'approved': return 'Running';
      case 'executed': return proposal.resultKey ? `Done: ${proposal.resultKey}` : 'Done';
      case 'rejected': return 'Dismissed';
      case 'failed': return 'Refused';
      default: return proposal.status;
    }
  }

  statusTone(proposal: ChatActionProposal): StatusTone {
    if (proposal.undoneAt) return 'neutral';
    switch (proposal.status) {
      case 'proposed': return proposal.requiresApproval ? 'warning' : 'info';
      case 'approved': return 'running';
      case 'executed': return 'success';
      case 'failed': return 'danger';
      default: return 'neutral';
    }
  }

  canUndo(proposal: ChatActionProposal): boolean {
    // A published document is no longer a Draft; it is archived from Documents instead.
    return proposal.status === 'executed' && proposal.undoable && !proposal.undoneAt && !!proposal.resultId
      && !(proposal.kind === 'document.create' && this.documentState(proposal) === 'published');
  }

  canOpen(proposal: ChatActionProposal): boolean {
    return proposal.status === 'executed' && !proposal.undoneAt && !!proposal.resultId
      && proposal.kind.startsWith('card.') && this.watchPathOf(proposal) !== null;
  }

  open(proposal: ChatActionProposal): void {
    const watchPath = this.watchPathOf(proposal);
    if (proposal.resultId && watchPath) this.openCard.emit({ jobId: proposal.resultId, watchPath });
  }

  private watchPathOf(proposal: ChatActionProposal): string | null {
    return this.watchPaths().find(entry => entry.name === proposal.project)?.path ?? null;
  }

  errorFor(proposal: ChatActionProposal): string | null {
    return this.errors()[proposal.id] ?? proposal.error ?? null;
  }

  decisionHref(id: string): string {
    return '#/decisions/' + encodeURIComponent(id);
  }

  resolve(decision: ChatDecision, choice: string): void {
    if (this.busy()) return;
    this.busy.set(decision.id);
    this.clearError(decision.id);
    this.http.post('/api/decision-records/' + encodeURIComponent(decision.id) + '/resolve-chat-proposal', { choice }).subscribe({
      next: () => {
        this.busy.set(null);
        this.changed.emit();
      },
      error: (err) => this.fail(decision.id, err),
    });
  }

  decide(proposal: ChatActionProposal, decision: ProposalDecision, previewId?: string): void {
    const contextKey = this.contextKey();
    if (!contextKey || this.busy() || (decision === 'approve' && proposal.impactPreview && !previewId)) return;
    this.busy.set(proposal.id);
    this.clearError(proposal.id);
    this.tasks.decideChatActionProposal(contextKey, proposal.id, decision,
      previewId ? changePreviewHeaders(previewId) : undefined).subscribe({
      next: () => {
        this.busy.set(null);
        if (this.verifying()?.id === proposal.id) this.verifying.set(null);
        this.changed.emit();
      },
      error: (err) => this.fail(proposal.id, err, `You confirm: ${decision} “${this.draftTitle(proposal)}”.`),
    });
  }

  stepUpFor(proposal: ChatActionProposal): StepUpTarget | null {
    const waiting = this.verifying();
    return waiting?.id === proposal.id ? waiting.target : null;
  }

  verified(id: string): void {
    this.verifying.set(null);
    this.clearError(id);
  }

  private clearError(id: string): void {
    this.errors.update(current => {
      const { [id]: _, ...rest } = current;
      return rest;
    });
  }

  private fail(id: string, err: { error?: { error?: string; message?: string }; message?: string } | null, sentence?: string): void {
    this.busy.set(null);
    const target = sentence ? refusedStepUp(err, STEP_UP_ACTIONS.teamMemberChange, sentence) : null;
    if (target) this.verifying.set({ id, target });
    const message = err?.error?.error || err?.error?.message || err?.message || 'The action could not be completed.';
    this.errors.update(current => ({ ...current, [id]: String(message) }));
    this.changed.emit();
  }
}

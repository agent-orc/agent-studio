import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TaskService } from '../../../../services/task.service';
import type { ChatActionProposal, OrchestratorChatTurn } from '../../models/orchestrator.model';
import type { WatchPathEntry } from '../../../../models/task.model';

type ProposalDecision = 'approve' | 'reject' | 'undo';

const KIND_TITLES: Readonly<Record<string, string>> = {
  'card.create': 'Create card',
  'card.move': 'Move card',
  'card.continue': 'Continue card',
  'dossier.document': 'Mark Dossier documented',
};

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
 * option A). A `card.create` into Backlog is a draft: one click creates it
 * and offers Undo. Every other proposal is an approval block that states the
 * effect and runs only after Approve. The Studio executes the action through
 * the board's own route as the person who clicked.
 */
@Component({
  selector: 'app-orchestrator-chat-proposals',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './orchestrator-chat-proposals.component.html',
  styleUrl: './orchestrator-chat-proposals.component.scss',
})
export class OrchestratorChatProposalsComponent {
  private readonly tasks = inject(TaskService);

  readonly turns = input.required<readonly OrchestratorChatTurn[]>();
  readonly contextKey = input.required<string | null>();
  /** Resolves the card an executed proposal touched to its project's watch path. */
  readonly watchPaths = input<readonly WatchPathEntry[]>([]);
  /** Emitted after a decision settled, so the host reads the transcript again. */
  readonly changed = output<void>();
  /** Emitted with the card an executed proposal created, moved or continued, for the host's detail panel. */
  readonly openCard = output<{ jobId: string; watchPath: string }>();

  readonly proposals = computed(() => visibleChatProposals(this.turns()));
  /** Proposal id with a request in flight. */
  readonly busy = signal<string | null>(null);
  /** Last refusal per proposal id, shown until the next decision. */
  readonly errors = signal<Readonly<Record<string, string>>>({});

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

  statusLabel(proposal: ChatActionProposal): string {
    if (proposal.undoneAt) return 'Undone';
    switch (proposal.status) {
      case 'proposed': return proposal.requiresApproval ? 'Needs approval' : 'Draft';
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
    return proposal.status === 'executed' && proposal.undoable && !proposal.undoneAt && !!proposal.resultId;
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

  decide(proposal: ChatActionProposal, decision: ProposalDecision): void {
    const contextKey = this.contextKey();
    if (!contextKey || this.busy()) return;
    this.busy.set(proposal.id);
    this.errors.update(current => {
      const { [proposal.id]: _, ...rest } = current;
      return rest;
    });
    this.tasks.decideChatActionProposal(contextKey, proposal.id, decision).subscribe({
      next: () => {
        this.busy.set(null);
        this.changed.emit();
      },
      error: (err) => {
        this.busy.set(null);
        const message = err?.error?.error || err?.error?.message || err?.message || 'The action could not be completed.';
        this.errors.update(current => ({ ...current, [proposal.id]: String(message) }));
        this.changed.emit();
      },
    });
  }
}

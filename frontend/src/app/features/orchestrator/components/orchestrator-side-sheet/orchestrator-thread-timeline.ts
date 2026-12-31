import { signal } from '@angular/core';
import type { ChatEvent } from 'coding-agent-chat/core';
import type { OrchestratorChatTurn } from '../../models/orchestrator.model';
import type { OptimisticOrchestratorChatTurn } from './orchestrator-side-sheet.util';

/** Local turns and action events stay with their originating context until reconciliation. */
export class OrchestratorThreadTimeline {
  private readonly localTurns = signal(new Map<string, OptimisticOrchestratorChatTurn[]>());
  private readonly localEvents = signal(new Map<string, ChatEvent[]>());

  turns(contextKey: string | null): readonly OptimisticOrchestratorChatTurn[] {
    return this.localTurns().get(contextKey ?? '') ?? [];
  }

  events(contextKey: string | null): readonly ChatEvent[] {
    return this.localEvents().get(contextKey ?? '') ?? [];
  }

  // A stopped turn can report its reply ID before history catches up.
  // An identical retry must only match questions after that reply.
  afterTurnId(contextKey: string, history: readonly OrchestratorChatTurn[]): string | undefined {
    const lastReply = this.turns(contextKey).filter(turn => turn.storedReplyId).at(-1);
    return lastReply?.storedReplyId ?? history.at(-1)?.id;
  }

  reconcile(contextKey: string, history: readonly OrchestratorChatTurn[]): void {
    if (!this.turns(contextKey).some(turn => turn.storedReplyId)) return;
    const stored = new Set(history.map(turn => turn.id));
    this.updateTurns(contextKey, turns => turns.filter(turn => !turn.storedReplyId || !stored.has(turn.storedReplyId)));
  }

  updateTurns(contextKey: string, update: (turns: OptimisticOrchestratorChatTurn[]) => OptimisticOrchestratorChatTurn[]): void {
    this.localTurns.update(current => {
      const turns = update(current.get(contextKey) ?? []);
      const next = new Map(current);
      if (turns.length) next.set(contextKey, turns);
      else next.delete(contextKey);
      return next;
    });
  }

  appendEvent(contextKey: string, event: ChatEvent): void {
    this.localEvents.update(current => new Map(current).set(contextKey, [...(current.get(contextKey) ?? []), event]));
  }
}

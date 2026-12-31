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

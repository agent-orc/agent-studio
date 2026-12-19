import { signal } from '@angular/core';
import type { ChatEvent } from 'coding-agent-chat/core';
import type { OrchestratorChatTurn } from '../../models/orchestrator.model';

/** Local turns and action events stay with their originating context until reconciliation. */
export class OrchestratorThreadTimeline {
  private readonly localTurns = signal(new Map<string, OrchestratorChatTurn[]>());
  private readonly localEvents = signal(new Map<string, ChatEvent[]>());

  turns(contextKey: string | null): readonly OrchestratorChatTurn[] {
    return this.localTurns().get(contextKey ?? '') ?? [];
  }

  events(contextKey: string | null): readonly ChatEvent[] {
    return this.localEvents().get(contextKey ?? '') ?? [];
  }

  updateTurns(contextKey: string, update: (turns: OrchestratorChatTurn[]) => OrchestratorChatTurn[]): void {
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

import { Injectable, computed, inject, signal, type Signal } from '@angular/core';
import type { CardChatView } from '../models/card-focus.model';
import { ChatComposerHandoffService } from './chat-composer-handoff.service';

/**
 * AGT-5860: the meeting point of the card page and the chat beside it. Both
 * are lazy features that must not import each other: the card page connects
 * what it shows, the Orchestrator side sheet reads it.
 */
@Injectable({ providedIn: 'root' })
export class CardChatService {
  private readonly source = signal<Signal<CardChatView | null> | null>(null);
  readonly view = computed(() => this.source()?.() ?? null);
  private readonly composer = inject(ChatComposerHandoffService);
  private readonly _asked = signal<{ taskKey: string; memberId: string } | null>(null);
  /** Whom the card page wants to ask; it waits until the chat, which may load first, takes it (AGT-5870). */
  readonly asked = this._asked.asReadonly();

  connect(view: Signal<CardChatView | null>): void {
    this.source.set(view);
  }

  /** Open the chat beside the open card with this member as the recipient. */
  ask(memberId: string): void {
    const card = this.view();
    if (!card) return;
    this._asked.set({ taskKey: card.taskKey, memberId });
    this.composer.opened.update(count => count + 1);
  }

  /** The member to ask on this card, taken once; null when nobody was named for it. */
  takeAsked(taskKey: string): string | null {
    const asked = this._asked();
    if (asked?.taskKey !== taskKey) return null;
    this._asked.set(null);
    return asked.memberId;
  }
}

import { Injectable, computed, signal, type Signal } from '@angular/core';
import type { CardChatView } from '../models/card-focus.model';

/**
 * AGT-5860: the meeting point of the card page and the chat beside it. Both
 * are lazy features that must not import each other: the card page connects
 * what it shows, the Orchestrator side sheet reads it.
 */
@Injectable({ providedIn: 'root' })
export class CardChatService {
  private readonly source = signal<Signal<CardChatView | null> | null>(null);
  readonly view = computed(() => this.source()?.() ?? null);

  connect(view: Signal<CardChatView | null>): void {
    this.source.set(view);
  }
}

import { Injectable, signal } from '@angular/core';
import type { CardRecipientChoice } from '../card-recipient';

const STORAGE_KEY = 'atp.studio.cardChatRecipients';
/** The oldest choices go first; a card nobody opened for so long starts from its tab again. */
const MAX_CARDS = 100;

/** AGT-5860: whom the person chose to ask on each card, kept in this browser. */
@Injectable({ providedIn: 'root' })
export class CardRecipientStore {
  private readonly choices = signal<readonly (readonly [string, string | null])[]>(read());

  choiceFor(taskKey: string): CardRecipientChoice | undefined {
    const entry = this.choices().find(([key]) => key === taskKey);
    return entry && { participantId: entry[1] };
  }

  choose(taskKey: string, participantId: string | null): void {
    this.choices.update(current =>
      [...current.filter(([key]) => key !== taskKey), [taskKey, participantId] as const].slice(-MAX_CARDS));
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(this.choices()));
    } catch {
      // Private mode or a full store: the choice stays for this session.
    }
  }
}

function read(): readonly (readonly [string, string | null])[] {
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '[]');
    return Array.isArray(stored) ? stored.filter(isChoice) : [];
  } catch {
    return [];
  }
}

function isChoice(value: unknown): value is [string, string | null] {
  return Array.isArray(value) && typeof value[0] === 'string' && (value[1] === null || typeof value[1] === 'string');
}

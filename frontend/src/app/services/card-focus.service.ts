import { Injectable, computed, inject, signal } from '@angular/core';
import { ChatComposerHandoffService } from './chat-composer-handoff.service';

/** The thing on a card a question is about. */
export interface CardFocus {
  readonly kind: 'line';
  /** Key of the card. */
  readonly task: string;
  readonly tab: string;
  readonly path: string;
  /** `42`, or `old-42` for a line the change removed. */
  readonly line: string;
  /** The commit the line was read from; null for the working tree. */
  readonly commit: string | null;
}

interface FocusQuestion {
  readonly focus: CardFocus;
  readonly text: string;
}

/**
 * Holds what the reader selected on a card, so the chat knows what the next
 * question is about, and which questions were sent about it. Questions are
 * kept until the page is loaded again.
 */
@Injectable({ providedIn: 'root' })
export class CardFocusService {
  private readonly _focus = signal<CardFocus | null>(null);
  private readonly _questions = signal<readonly FocusQuestion[]>([]);
  private readonly composer = inject(ChatComposerHandoffService);

  readonly focus = this._focus.asReadonly();
  /** The focus in words, for the chat context. */
  readonly label = computed(() => {
    const focus = this._focus();
    if (!focus) return null;
    const line = focus.line.startsWith('old-') ? `removed line ${focus.line.slice(4)}` : `line ${focus.line}`;
    return `${focus.path} ${line}${focus.commit ? ` (commit ${focus.commit.slice(0, 10)})` : ''}`;
  });

  set(focus: CardFocus | null): void {
    this._focus.set(focus);
  }

  /** Open the chat; its next message is about the current focus. */
  ask(): void {
    if (this._focus()) this.composer.opened.update(count => count + 1);
  }

  /** The focus, when it belongs to this card. */
  focusOf(task: string | null | undefined): CardFocus | null {
    const focus = this._focus();
    return focus && task && focus.task.toLowerCase() === task.toLowerCase() ? focus : null;
  }

  recordQuestion(focus: CardFocus, text: string): void {
    this._questions.update(questions => [...questions, { focus, text }]);
  }

  /** Line to the questions sent about it, for one file of a card. */
  questionsOf(task: string, path: string): ReadonlyMap<string, readonly string[]> {
    const lines = new Map<string, string[]>();
    for (const { focus, text } of this._questions()) {
      if (focus.task !== task || focus.path !== path) continue;
      const questions = lines.get(focus.line);
      if (questions) questions.push(text);
      else lines.set(focus.line, [text]);
    }
    return lines;
  }
}

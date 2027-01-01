import { HttpErrorResponse } from '@angular/common/http';
import { signal } from '@angular/core';

const MISSING_ROUTE = 'Not available in this version';

/** The sentence of a refusal, or `fallback` when the server sent none. */
export function sentenceOf(error: unknown, fallback: string): string {
  if (!(error instanceof HttpErrorResponse)) return fallback;
  const sentence: unknown = (error.error as { error?: unknown } | null)?.error;
  if (typeof sentence === 'string' && sentence.trim()) return sentence;
  return error.status === 404 ? `${MISSING_ROUTE}.` : fallback;
}

/**
 * Saves a choice at once, one request at a time: quick changes arrive in their
 * order, and only the newest of the waiting ones is sent. `wanted` is what the
 * page shows until the server has it; a refused choice goes back.
 */
export class SaveQueue<T> {
  readonly wanted = signal<T | null>(null);
  readonly failure = signal<string | null>(null);
  private sending = false;

  /** `send` puts what the server stored into the page before it resolves. */
  constructor(private readonly send: (value: T) => Promise<void>) {}

  async save(value: T): Promise<void> {
    this.wanted.set(value);
    this.failure.set(null);
    if (this.sending) return;
    this.sending = true;
    try {
      for (let next = this.wanted(); next !== null; next = this.wanted()) {
        try {
          await this.send(next);
        } catch (error) {
          if (this.wanted() !== next) continue;
          this.failure.set(sentenceOf(error, 'The change was not saved. Try again.'));
        }
        if (this.wanted() === next) this.wanted.set(null);
      }
    } finally {
      this.sending = false;
    }
  }
}

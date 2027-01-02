import { Injectable, signal } from '@angular/core';
import { copyTextToClipboard } from './clipboard.util';

/**
 * AGT-5177: text another surface hands to the chat composer, such as a reference
 * copied in a work app. The text waits here until a composer takes it, so it
 * survives the chat dock loading on first open. Requests that arrive before the
 * composer takes them join with a blank line.
 */
@Injectable({ providedIn: 'root' })
export class ChatComposerHandoffService {
  private readonly _pending = signal<string | null>(null);
  readonly pending = this._pending.asReadonly();
  /** Counts the requests to open the composer without a text (AGT-5861). */
  readonly opened = signal(0);

  /** Queue `text` for the composer and copy it to the clipboard. */
  deliver(text: string): void {
    const value = text.trim();
    if (!value) return;
    this._pending.update(current => current ? `${current}\n\n${value}` : value);
    void copyTextToClipboard(value);
  }

  /** Start a message to a team member: the composer opens with the member's `@handle`. */
  address(handle: string): void {
    this._pending.set(`${handle} `);
  }

  /** The waiting text, removed from the queue; null when nothing waits. */
  take(): string | null {
    const value = this._pending();
    this._pending.set(null);
    return value;
  }
}

/** Appends handed-off text after a draft the owner already typed. */
export function appendToDraft(draft: string, text: string): string {
  return draft.trim() ? `${draft.replace(/\s+$/, '')}\n\n${text}` : text;
}

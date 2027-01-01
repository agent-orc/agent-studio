import { Injectable, signal } from '@angular/core';
import type { ConceptPreview } from '../concept-preview.model';

/**
 * AGT-5027: previews the owner added to a concept card for this browser
 * session. Held in memory only: they survive a tab switch on the card and are
 * gone after a page reload. Nothing is stored on the card or sent to the server.
 */
@Injectable({ providedIn: 'root' })
export class ConceptPreviewSessionStore {
  private readonly entries = signal<Readonly<Record<string, readonly ConceptPreview[]>>>({});
  private sequence = 0;

  readonly all = this.entries.asReadonly();

  /** The next session id suffix; unique for the page's lifetime. */
  next(): number {
    this.sequence += 1;
    return this.sequence;
  }

  add(cardKey: string, preview: ConceptPreview): void {
    this.entries.update(current => ({ ...current, [cardKey]: [...(current[cardKey] ?? []), preview] }));
  }

  remove(cardKey: string, id: string): void {
    this.entries.update(current => ({ ...current, [cardKey]: (current[cardKey] ?? []).filter(item => item.id !== id) }));
  }
}

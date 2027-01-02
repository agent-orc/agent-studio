import { Injectable, inject } from '@angular/core';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import { LiveAnswer, type LiveSource } from '../../../services/live-answer';
import type { CardBrief } from '../models/card-brief.model';

/** Keeps the brief of one card fresh; the page provides it, so it ends with the page. */
@Injectable()
export class CardBriefService extends LiveAnswer<CardBrief> {
  private readonly copy = inject(DeviceCopyStore);
  private card: LiveSource<CardBrief> | null = null;

  /** Shows this card and keeps it fresh; returns the function that stops it. */
  show(key: string): () => void {
    this.forget();
    // Links write a key in both cases; the copy has one.
    const stored = key.toUpperCase();
    this.card = {
      url: `/api/operator/cards/${encodeURIComponent(key)}/brief`,
      refusals: [403, 404],
      read: () => this.copy.readOpened<CardBrief>('card', stored),
      write: value => this.copy.writeOpened('card', stored, value),
      remove: () => this.copy.removeOpened('card', stored),
    };
    return this.watch();
  }

  protected source(): LiveSource<CardBrief> {
    if (!this.card) throw new Error('No card is shown.');
    return this.card;
  }
}

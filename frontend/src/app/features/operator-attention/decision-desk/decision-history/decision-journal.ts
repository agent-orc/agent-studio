import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { EMPTY, expand, reduce } from 'rxjs';
import type { MagazineLocation } from '../../../studio-shell/studio-shell.types';

type ArticleRevision = Required<Pick<MagazineLocation, 'scope' | 'slug' | 'revision'>>;

export interface JournalDecision {
  receiptId: string;
  attribution: 'direct' | 'delegated' | 'unknown';
  subject: string | null;
  choice: string;
  reason: string;
  delegatedBy: string | null;
  grantId: string | null;
  approvalId: string | null;
  approvedBy: string | null;
  lane: string;
  followUp: string | null;
  nextRoundId: string | null;
  instruction: string | null;
  timeline: string | null;
}

export interface DecisionJournalEntry {
  decisionId?: string | null;
  cursor: number;
  actor: string;
  timeUtc: string;
  project: string;
  text: string;
  cardKeys: string[];
  auditIds: string[];
  decision: JournalDecision | null;
  article: ArticleRevision | null;
  articleRestricted: boolean;
}

interface JournalPage {
  entries: DecisionJournalEntry[];
  cursor: number;
}

@Injectable({ providedIn: 'root' })
export class DecisionHistory {
  private readonly http = inject(HttpClient);

  read() {
    const page = (after: number) => this.http.get<JournalPage>('/api/operator/log', {
      params: { kind: 'decided', after },
    });
    let cursor = 0;
    return page(cursor).pipe(
      expand(result => {
        if (result.cursor <= cursor) return EMPTY;
        cursor = result.cursor;
        return page(cursor);
      }),
      reduce((entries, result) => entries.concat(result.entries), [] as DecisionJournalEntry[]),
    );
  }
}

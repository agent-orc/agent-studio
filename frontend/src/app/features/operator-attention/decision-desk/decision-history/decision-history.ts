import { HttpClient } from '@angular/common/http';
import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, Injectable, inject, input } from '@angular/core';
import { EMPTY, expand, reduce } from 'rxjs';
import { magazineHref } from '../../../studio-shell/services/studio-route';
import type { MagazineLocation } from '../../../studio-shell/studio-shell.types';
import { receiptEffect } from '../decision-action.service';
import { deliveryActionLabels } from '../decision-detail';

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

@Component({
  selector: 'app-decision-history',
  imports: [DatePipe],
  templateUrl: './decision-history.html',
  styleUrl: './decision-history.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionHistoryComponent {
  readonly entries = input.required<readonly DecisionJournalEntry[] | null>();
  readonly error = input.required<boolean>();
  readonly journalArticleHref = magazineHref;
  readonly receiptEffect = receiptEffect;
  readonly reopenReceipt = reopenDecisionReceipt;

  journalChoice(decision: JournalDecision): string {
    return deliveryActionLabels[decision.choice] ?? decision.choice;
  }

  journalAttribution(decision: JournalDecision | null): string {
    if (decision?.attribution === 'delegated') return 'Delegated operator decision';
    if (decision?.attribution === 'direct') return 'Direct human decision';
    return 'Attribution unknown';
  }
}

export function reopenDecisionReceipt(project: string, receipt: string): string {
  const params = new URLSearchParams({ decisionProject: project, decisionReceipt: receipt });
  return '?' + params.toString() + '#/decision-desk';
}

import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, TemplateRef, computed, effect, inject, input, output } from '@angular/core';
import { magazineHref } from '../../../../core/navigation/studio-route';
import { DecisionActionService, receiptEffect, reopenDecisionReceipt } from '../decision-action.service';
import { DecisionReceiptComponent } from '../decision-receipt/decision-receipt';
import type { DecisionLink } from '../decision-detail';
import { deliveryActionLabels } from '../decision-detail';
import type { DecisionJournalEntry, JournalDecision } from './decision-journal';

@Component({
  selector: 'app-decision-history',
  imports: [DatePipe, DecisionReceiptComponent],
  templateUrl: './decision-history.html',
  styleUrl: './decision-history.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionHistoryComponent {
  /** The receipt opened from a link stays visible even when the journal already lists it. */
  readonly opened = input<string | null>(null);
  readonly linkTemplate = input.required<TemplateRef<{ $implicit: DecisionLink; label?: string }>>();
  /** True once the journal read finished with no entries and no recent receipt to show. */
  readonly emptyChange = output<boolean>();
  readonly entries = input<readonly DecisionJournalEntry[] | null>(null);
  readonly error = input(false);
  readonly retry = output<void>();
  private readonly actions = inject(DecisionActionService);
  /** Only receipts with a recorded outcome count as answers; journal rows replace their receipts. */
  /** A receipt opened from a link that has no recorded outcome is named, not shown as an answer. */
  readonly openedUnconfirmed = computed(() => this.actions.receipts().some(({ receipt }) =>
    receipt.id === this.opened() && (receipt.status !== 'applied' || !receipt.effect)));
  readonly recentAnswers = computed(() => {
    const projected = new Set(this.entries()?.map(row => row.decision?.receiptId));
    return this.actions.receipts().filter(({ receipt }) =>
      receipt.status === 'applied' && receipt.effect && (receipt.id === this.opened() || !projected.has(receipt.id)));
  });
  readonly journalArticleHref = magazineHref;
  readonly receiptEffect = receiptEffect;
  readonly reopenReceipt = reopenDecisionReceipt;

  constructor() {
    effect(() => this.emptyChange.emit(this.entries()?.length === 0 && !this.error() && !this.recentAnswers().length));
  }

  journalChoice(decision: JournalDecision): string {
    return deliveryActionLabels[decision.choice] ?? decision.choice;
  }

  journalAttribution(decision: JournalDecision | null): string {
    if (decision?.attribution === 'delegated') return 'Delegated operator decision';
    if (decision?.attribution === 'direct') return 'Direct human decision';
    return 'Attribution unknown';
  }
}

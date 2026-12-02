import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, TemplateRef, computed, effect, inject, input, output, signal } from '@angular/core';
import { magazineHref } from '../../../studio-shell/services/studio-route';
import { DecisionActionService, receiptEffect, reopenDecisionReceipt } from '../decision-action.service';
import { DecisionReceiptComponent } from '../decision-receipt/decision-receipt';
import type { DecisionLink } from '../decision-detail';
import { deliveryActionLabels } from '../decision-detail';
import { DecisionHistory, type DecisionJournalEntry, type JournalDecision } from './decision-journal';

@Component({
  selector: 'app-decision-history',
  imports: [DatePipe, DecisionReceiptComponent],
  templateUrl: './decision-history.html',
  styleUrl: './decision-history.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionHistoryComponent {
  /** Changing this value reads the journal again. */
  readonly reload = input(0);
  /** The receipt opened from a link stays visible even when the journal already lists it. */
  readonly opened = input<string | null>(null);
  readonly linkTemplate = input.required<TemplateRef<{ $implicit: DecisionLink; label?: string }>>();
  /** True once the journal read finished with no entries and no recent receipt to show. */
  readonly emptyChange = output<boolean>();
  readonly entries = signal<readonly DecisionJournalEntry[] | null>(null);
  readonly error = signal(false);
  private readonly journal = inject(DecisionHistory);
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
    effect(onCleanup => {
      this.reload();
      this.publish(null, false);
      const subscription = this.journal.read().subscribe({
        next: entries => this.publish(entries.sort((a, b) =>
          Date.parse(b.timeUtc) - Date.parse(a.timeUtc) || b.cursor - a.cursor), false),
        error: () => this.publish(null, true),
      });
      onCleanup(() => subscription.unsubscribe());
    });
    effect(() => this.emptyChange.emit(this.entries()?.length === 0 && !this.error() && !this.recentAnswers().length));
  }

  private publish(entries: readonly DecisionJournalEntry[] | null, error: boolean): void {
    this.entries.set(entries);
    this.error.set(error);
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

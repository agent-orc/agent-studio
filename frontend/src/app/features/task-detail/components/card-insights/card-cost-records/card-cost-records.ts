import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { CardCost } from '../../../../../domain/tokens/card-cost.model';
import { costRow, emptyCost, usd } from '../card-cost.util';

/** Every record behind the sum: the attempts, then the review steps, each with its own sum. */
@Component({
  selector: 'app-card-cost-records',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './card-cost-records.html',
  styleUrl: './card-cost-records.scss',
})
export class CardCostRecordsComponent {
  readonly cost = input<CardCost | null>(null);

  readonly view = computed(() => {
    const cost = this.cost();
    if (!cost) return null;
    return {
      empty: emptyCost(cost),
      contained: cost.records.some(record => record.containedInLater),
      groups: [
        { name: 'Attempts', sum: usd(Math.max(0, cost.costUsd - cost.reviewsCostUsd)), rows: cost.records.map(costRow) },
        { name: 'Reviews', sum: usd(cost.reviewsCostUsd), rows: cost.reviews.map(costRow) },
      ].filter(group => group.rows.length > 0),
    };
  });
}

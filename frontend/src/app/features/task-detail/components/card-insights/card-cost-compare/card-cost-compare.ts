import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { CardCost } from '../../../../../domain/tokens/card-cost.model';
import { emptyCost, usd } from '../card-cost.util';

/** This card beside the finished cards of the project that are nearest in cost. */
@Component({
  selector: 'app-card-cost-compare',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './card-cost-compare.html',
  styleUrl: './card-cost-compare.scss',
})
export class CardCostCompareComponent {
  readonly cost = input<CardCost | null>(null);

  readonly view = computed(() => {
    const cost = this.cost();
    if (!cost) return null;
    const empty = emptyCost(cost)
      ?? (cost.compared.some(card => !card.thisCard) ? null : `No other card with a cost was finished in this project in the last ${cost.comparedDays} days.`);
    const highest = Math.max(...cost.compared.map(card => card.costUsd), 0) || 1;
    return {
      empty,
      note: `Finished cards of this project in the last ${cost.comparedDays} days, nearest in cost`,
      each: emptyCost(cost) ? null : usd(cost.costPer100LinesUsd),
      cards: cost.compared.map(card => ({
        key: card.key, title: card.title, thisCard: card.thisCard, href: `#/tasks/${encodeURIComponent(card.key)}`,
        cost: usd(card.costUsd), each: usd(card.costPer100LinesUsd), share: card.costUsd / highest,
      })),
    };
  });
}

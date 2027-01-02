import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { CardCost } from '../../../../../domain/tokens/card-cost.model';
import { costParts, emptyCost, usd } from '../card-cost.util';

/** What this card cost at list prices, and for which kind of work. */
@Component({
  selector: 'app-card-cost-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './card-cost-panel.html',
  styleUrl: './card-cost-panel.scss',
})
export class CardCostPanelComponent {
  readonly cost = input<CardCost | null>(null);
  readonly loadState = input<'idle' | 'ready' | 'error'>('ready');

  readonly view = computed(() => {
    const cost = this.cost();
    return cost && !emptyCost(cost)
      ? { sum: usd(cost.costUsd), parts: costParts(cost), subscription: cost.subscription, complete: cost.costComplete } : null;
  });
  readonly empty = computed(() => {
    const cost = this.cost();
    if (cost) return emptyCost(cost);
    return this.loadState() === 'idle' ? 'Loading the cost of this card…' : 'The cost of this card could not be read.';
  });
}

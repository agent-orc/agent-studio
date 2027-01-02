import type { CardCost, CardCostPartKind, CardCostRecord } from '../../../../domain/tokens/card-cost.model';
import { formatDayTime } from '../../../../services/format.util';

const USD = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' });
const COUNT = new Intl.NumberFormat('en-US');

const PART_LABELS: Readonly<Record<CardCostPartKind, string>> = {
  build: 'Build', repairs: 'Repairs and joining', reviews: 'Reviews',
};

export interface CostRow {
  counted: string;
  what: string;
  model: string;
  written: string;
  newInput: string;
  readAgain: string;
  cost: string;
  contained: boolean;
}

/** `$10.80`; an amount that rounds to nothing says so, and a missing one is a dash. */
export function usd(value: number | null): string {
  if (value == null) return '–';
  return value > 0 && value < 0.005 ? '<$0.01' : USD.format(value);
}

export function costParts(cost: CardCost): { part: CardCostPartKind; label: string; cost: string; share: number }[] {
  return cost.parts.filter(part => part.costUsd > 0).map(part => ({
    part: part.part, label: PART_LABELS[part.part], cost: usd(part.costUsd), share: cost.costUsd > 0 ? part.costUsd / cost.costUsd * 100 : 0,
  }));
}

export function costRow(record: CardCostRecord): CostRow {
  return {
    counted: formatDayTime(record.at),
    what: record.run != null ? `Attempt ${record.run}` : stepLabel(record.step),
    model: record.model || '–',
    written: COUNT.format(record.written), newInput: COUNT.format(record.newInput), readAgain: COUNT.format(record.readAgain),
    cost: usd(record.costUsd), contained: record.containedInLater,
  };
}

/** Why the card has no cost to show, or null when it has. */
export function emptyCost(cost: CardCost): string | null {
  if (cost.records.length + cost.reviews.length > 0) return null;
  return cost.started ? 'No usage is recorded for this card, so its cost is not known.' : 'This card has not started, so it has no cost yet.';
}

/** `aspect-code-quality` reads `Code quality`. */
function stepLabel(step: string | null): string {
  const words = (step ?? '').replace(/^(aspect|post|pre)-/, '').replaceAll('-', ' ').trim().replace(/^ui\b/, 'UI');
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : 'Other call';
}

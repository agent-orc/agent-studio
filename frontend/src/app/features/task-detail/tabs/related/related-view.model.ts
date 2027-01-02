import type { CardConnection, CardConnections, CardRelation } from '../../../../models/card-connections.model';
import type { TaskReferences } from '../../../../models/task.model';

/** Cards shown on one side of the drawing before the box "3 more". */
const SHOWN = 4;

export const RELATION_WORDS: Record<CardRelation, string> = {
  blockedBy: 'Blocks this card',
  blocks: 'Blocked by this card',
  related: 'Related',
  supersedes: 'Replaced by this card',
  supersededBy: 'Replaces this card',
  followUpOf: 'This card follows it',
  followUp: 'Follow-up of this card',
  repairOf: 'Repaired by this card',
};

interface MapSide { cards: CardConnection[]; more: number }

export interface ConnectionMap {
  empty: boolean;
  needed: MapSide;
  builds: MapSide;
  repairs: MapSide;
  others: MapSide;
  /** The first cards of the table below. */
  files: MapSide;
  filesTitle: string;
}

const side = (cards: CardConnection[]): MapSide => ({ cards: cards.slice(0, SHOWN), more: Math.max(0, cards.length - SHOWN) });

export function connectionMap(data: CardConnections): ConnectionMap {
  const files = side(data.sameFiles.cards);
  const total = data.sameFiles.cards.length;
  return {
    empty: [data.neededFirst, data.buildsOn, data.repairs, data.others, data.sameFiles.cards].every(list => list.length === 0),
    needed: side(data.neededFirst), builds: side(data.buildsOn), repairs: side(data.repairs), others: side(data.others), files,
    filesTitle: `Changed the same files at the same time, ${files.cards.length} of ${total}`,
  };
}

export const hiddenNote = (hidden: number): string | null => hidden === 0 ? null
  : `${hidden} ${hidden === 1 ? 'card' : 'cards'} you may not read ${hidden === 1 ? 'is' : 'are'} left out`;

export const repairLabel = (card: CardConnection, branch: string): string =>
  card.broughtDelivery ? `Brought it to ${branch}` : 'Repairs the delivery';

/** Why the table of the same files has no row. */
export function noFilesReason(data: CardConnections): string {
  const { gap, rule, busyFiles } = data.sameFiles;
  if (gap === 'not-started') return 'No agent has worked on this card yet, so no file can be compared.';
  if (gap === 'no-files') return rule === 'stops'
    ? 'The record of the stops holds no files, so no card can be compared.'
    : 'No source file of this card is recorded, so no card can be compared.';
  if (gap === 'no-merge-time') return 'The time of the merge is not recorded, so no card can be compared.';
  if (busyFiles > 0) return 'No other card changed the same files. Files that more than 40 cards changed in 60 days are left out.';
  return rule === 'stops' ? 'The record of the stops names no other card.' : 'No other card changed the same files between the start and the merge.';
}

/** Relations another card can record. `followUpOf` is one when that card names this one in its `raisedFollowUps`. */
const INCOMING: readonly CardRelation[] = ['blocks', 'supersededBy', 'followUp', 'followUpOf', 'related'];

/** The cards this card names with a relation that another card can record as well. */
export const namedCards = (own: Partial<TaskReferences> | null | undefined): ReadonlySet<string> =>
  new Set([...(own?.relatedTo ?? []), ...(own?.raisedFollowUps ?? []), ...(own?.followUpOf ?? [])].map(key => key.toUpperCase()));

/** Cards that name this one, or repair it, without the ones the card itself names: the list below the drawing has those. */
export function linkedBy(data: CardConnections | null, named: ReadonlySet<string>): { key: string; title?: string | null; word: string }[] {
  if (!data) return [];
  return [
    ...data.repairs.map(card => ({ key: card.key, title: card.title, word: repairLabel(card, data.integrationBranch) })),
    ...data.others.filter(card => card.relation && INCOMING.includes(card.relation) && !named.has(card.key.toUpperCase()))
      .map(card => ({ key: card.key, title: card.title, word: RELATION_WORDS[card.relation!] })),
  ];
}

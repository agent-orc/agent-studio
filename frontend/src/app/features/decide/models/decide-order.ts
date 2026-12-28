import { sameWalk, type DecideItem } from './decide-item';

const DAY_MS = 86_400_000;
/** More finished results than this leave the groups and form one row of their own. */
const MAX_RESULTS = 10;
/** The length of a round, and what a long group shows first. */
export const SHOWN_FIRST = 5;
/** Reading time and choice of one item, for "About 4 minutes". */
const MINUTES_PER_ITEM = 2 / 3;
const NUMBERS = ['No', 'One', 'Two', 'Three', 'Four', 'Five', 'Six', 'Seven', 'Eight', 'Nine', 'Ten'];
const PERMISSIONS = ['operator-approval.pending|', 'team-rights.ending|', 'team-standstill|'];

export type DecideKindName = 'Question' | 'Result' | 'Stuck' | 'Permission' | 'Document';

export interface DecideOrderGroup {
  readonly id: 'due' | 'held' | 'later';
  readonly title: string;
  readonly items: readonly DecideItem[];
}

export interface DecideOrder {
  readonly groups: readonly DecideOrderGroup[];
  /** The finished results that have a list of their own; empty while they stand in the groups. */
  readonly results: readonly DecideItem[];
}

/** What a waiting item is, in one word. Rules and goals count as questions. */
export function kindName(item: DecideItem): DecideKindName {
  if (item.group === 'accept') return 'Result';
  if (item.group === 'stuck') return 'Stuck';
  if (PERMISSIONS.some(prefix => item.occurrenceId.startsWith(prefix))) return 'Permission';
  return item.subjectKind === 'dossier' ? 'Document' : 'Question';
}

/** The date of an item; a whole day has no time and lasts until its end on this device. */
export function dueOf(item: DecideItem): { readonly at: Date; readonly wholeDay: boolean } | null {
  const at = item.dueAt ? new Date(item.dueAt) : null;
  if (!at || Number.isNaN(at.getTime())) return null;
  if (at.getTime() % DAY_MS !== 0) return { at, wholeDay: false };
  return { at: new Date(at.getUTCFullYear(), at.getUTCMonth(), at.getUTCDate(), 23, 59, 59, 999), wholeDay: true };
}

/** The most urgent first: a date within 24 hours, then the most cards that wait, then the longest wait. */
export function decideOrder(items: readonly DecideItem[], nowMs: number): DecideOrder {
  const finished = items.filter(item => item.group === 'accept');
  const results = finished.length > MAX_RESULTS ? byWait(finished) : [];
  const rows = byWait(results.length > 0 ? items.filter(item => item.group !== 'accept') : items);
  const deadline = (item: DecideItem) => dueOf(item)?.at.getTime() ?? Infinity;
  const isDue = (item: DecideItem) => deadline(item) - nowMs <= DAY_MS;
  const held = (item: DecideItem) => item.heldCards ?? 0;
  const groups: DecideOrderGroup[] = [
    { id: 'due', title: 'Due today', items: rows.filter(isDue).sort((a, b) => deadline(a) - deadline(b)) },
    { id: 'held', title: 'Work waits for it', items: rows.filter(item => !isDue(item) && held(item) > 0).sort((a, b) => held(b) - held(a)) },
    { id: 'later', title: 'When you have time', items: rows.filter(item => !isDue(item) && held(item) === 0) },
  ];
  return { groups: groups.filter(group => group.items.length > 0), results };
}

/** Every item of the list from top to bottom. */
export function orderedItems(order: DecideOrder): readonly DecideItem[] {
  return [...order.groups.flatMap(group => group.items), ...order.results];
}

/** The items that follow each other when the person opens `from` in the list. */
export function walkFrom(order: DecideOrder, from: DecideItem): readonly DecideItem[] {
  return order.results.some(item => item.occurrenceId === from.occurrenceId)
    ? order.results.filter(item => sameWalk(item, from)) : order.groups.flatMap(group => group.items);
}

/** "Two due today, work waits for 2 more. The rest can wait." */
export function decideLead(order: DecideOrder): string {
  const size = (id: DecideOrderGroup['id']) => order.groups.find(group => group.id === id)?.items.length ?? 0;
  const [due, held, later] = [size('due'), size('held'), size('later') + order.results.length];
  if (due + held + later === 0) return 'Nothing waits for you.';
  if (due + held === 0) return 'Nothing is urgent.';
  const urgent = due > 0 ? `${numberWord(due)} due today${held > 0 ? `, work waits for ${held} more` : ''}.` : `Work waits for ${held === 1 ? 'one answer' : `${held} answers`}.`;
  return later > 0 ? `${urgent} The rest can wait.` : urgent;
}

/** "About 4 minutes" */
export function effortText(count: number): string {
  const minutes = Math.max(1, Math.round(count * MINUTES_PER_ITEM));
  return `About ${minutes} ${minutes === 1 ? 'minute' : 'minutes'}`;
}

/** "Two", and digits above ten. */
export function numberWord(value: number): string {
  return NUMBERS[value] ?? String(value);
}

function byWait(items: readonly DecideItem[]): DecideItem[] {
  return [...items].sort((a, b) => Date.parse(a.waitingSince) - Date.parse(b.waitingSince));
}

export type QuickTarget = 'beta' | 'master';

export interface WishCard {
  key: string;
  state: string;
  title: string;
  quick: { target: QuickTarget; at: string };
}

interface WishRecord {
  server?: boolean;
  job?: { state: string; step?: string | null } | null;
  cardKey: string;
  state: string;
  target: QuickTarget;
  reason?: string | null;
  states: { state: string; atUtc: string }[];
  live?: { atUtc: string; address?: string | null } | null;
  check?: { failedStep?: string | null; pictures: { name: string; width: number }[] } | null;
}

export interface WishSnapshot {
  project: string;
  targets: { target: QuickTarget; note: string | null }[];
  quickChanges?: 'off' | 'beta' | 'beta-and-master';
  quickChangesNote?: string | null;
  cards: WishCard[];
  changes: { record: WishRecord; current?: boolean; above: string[] }[];
}

export function endpoint(project: string): string {
  return `/api/projects/${encodeURIComponent(project)}/deploy/quick-changes`;
}

export function visibleChanges(snapshot: WishSnapshot) {
  const keys = new Set(snapshot.changes.map(item => item.record.cardKey));
  const pending = snapshot.cards.filter(card => card.quick && !keys.has(card.key)).map(card => ({
    card, record: null, above: [] as string[], restartsOnUndo: false,
  }));
  const cards = new Map(snapshot.cards.map(card => [card.key, card]));
  const servers = new Set(snapshot.changes.filter(change => change.record.server).map(change => change.record.cardKey));
  const recorded = snapshot.changes.filter(item => item.current !== false || item.record.reason
    || !['live', 'tested'].includes(item.record.state)).map(item => ({
    ...item,
    restartsOnUndo: item.record.server === true || item.above.some(key => servers.has(key)),
    card: cards.get(item.record.cardKey),
  }));
  return [...pending, ...recorded].sort((a, b) => Date.parse(b.card?.quick.at ?? b.record!.states[0].atUtc)
    - Date.parse(a.card?.quick.at ?? a.record!.states[0].atUtc));
}

export type WishView = ReturnType<typeof visibleChanges>[number];

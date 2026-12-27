/** Geometry of the team chart lines. All coordinates are relative to the chart. */
export interface Box {
  left: number;
  top: number;
  right: number;
  bottom: number;
}

export interface TierBox {
  /** The row label, which stands above the horizontal line. */
  label: Box;
  /** The area of the cards; the frame when the row is framed. */
  body: Box;
  cards: ReadonlyMap<string, Box>;
  framed: boolean;
}

type Segment = readonly [x1: number, y1: number, x2: number, y2: number];

/** Distances above the cards of a row; `.tier-members` reserves the space (`--lanes`). */
const RELATION_OFFSET = 8;
const TRUNK_OFFSET = 16;
const LANE = 8;
/** Keeps a line clear of a label, and a relation clear of the trunk of the same card. */
const LABEL_GAP = 8;
const RELATION_SHIFT = 16;

const middle = (box: Box): number => (box.left + box.right) / 2;

function draw(segments: readonly Segment[]): string {
  return segments.map(([x1, y1, x2, y2]) => `M ${x1} ${y1} L ${x2} ${y2}`).join(' ');
}

function crosses(segments: readonly Segment[], boxes: readonly Box[]): boolean {
  return segments.some(([x1, y1, x2, y2]) => boxes.some(box =>
    Math.max(x1, x2) > box.left && Math.min(x1, x2) < box.right && Math.max(y1, y2) > box.top && Math.min(y1, y2) < box.bottom));
}

/** The place where a line leaves the lower edge of a box: its middle, or right of the label below it. */
function exit(box: Box, label: Box): number {
  return Math.max(middle(box), label.right + LABEL_GAP);
}

/** One trunk per manager in the space between two rows, or one line to the frame of the lower row. */
export function reportingLines(upper: TierBox, lower: TierBox, managersOf: ReadonlyMap<string, readonly string[]>): string[] {
  const reports = new Map<string, number[]>();
  for (const [id, card] of lower.cards) {
    for (const manager of managersOf.get(id) ?? []) {
      if (upper.cards.has(manager)) reports.set(manager, [...(reports.get(manager) ?? []), middle(card)]);
    }
  }
  if (!reports.size) return [];
  const start = (manager: string): readonly [x: number, y: number] => {
    const card = upper.cards.get(manager)!;
    const x = exit(card, lower.label);
    // A manager with cards below it in the frame: the line starts at the frame, the row label names the manager.
    return crosses([[x, card.bottom, x, upper.body.bottom]], [...upper.cards.values()])
      ? [exit(upper.body, lower.label), upper.body.bottom] : [x, card.bottom];
  };
  const base = lower.body.top - TRUNK_OFFSET;
  if (lower.framed) {
    const all = [...reports.keys()].map(start);
    // One manager behind other cards: a single line from frame to frame, the labels name the managers.
    const atFrame = all.find(([, y]) => y === upper.body.bottom);
    const starts = upper.framed && atFrame ? [atFrame] : all;
    const xs = starts.map(([x]) => x);
    const [from, to] = [Math.min(...xs), Math.max(...xs)];
    const entry = (from + to) / 2;
    return [draw([...starts.map(([x, y]): Segment => [x, y, x, base]), [from, base, to, base], [entry, base, entry, lower.body.top]])];
  }
  return [...reports].map(([manager, xs], index) => {
    const [center, y] = start(manager);
    const others = [...reports].filter(([id]) => id !== manager).flatMap(([, stems]) => stems);
    // Two vertical lines of different managers must not lie on each other.
    const x = others.some(stem => Math.abs(stem - center) < LANE) ? center + RELATION_SHIFT : center;
    const lane = base - (reports.size - 1 - index) * LANE;
    return draw([[x, y, x, lane], [Math.min(x, ...xs), lane, Math.max(x, ...xs), lane],
      ...xs.map((stem): Segment => [stem, lane, stem, lower.body.top])]);
  });
}

/** The dashed line of a relation inside one row or between neighbouring rows; null when it would cross a card or a label. */
export function relationLine(tiers: readonly TierBox[], from: string, to: string): string | null {
  const rows = [from, to].map(id => tiers.findIndex(tier => tier.cards.has(id)));
  if (from === to || rows.includes(-1) || Math.abs(rows[0] - rows[1]) > 1) return null;
  const lower = tiers[Math.max(...rows)];
  const y = lower.body.top - RELATION_OFFSET;
  const ends = [from, to].map((id, index): Segment => {
    const card = tiers[rows[index]].cards.get(id)!;
    const inUpperRow = rows[index] < Math.max(...rows);
    const x = (inUpperRow ? exit(card, lower.label) : middle(card)) + RELATION_SHIFT;
    return [x, inUpperRow ? card.bottom : card.top, x, y];
  });
  const segments = [...ends, [ends[0][0], y, ends[1][0], y] as const];
  return crosses(segments, tiers.flatMap(tier => [tier.label, ...tier.cards.values()])) ? null : draw(segments);
}

import { reportingLines, relationLine, type Box, type TierBox } from './team-roster.lines';

const box = (left: number, top: number, width = 208, height = 100): Box => ({ left, top, right: left + width, bottom: top + height });
const tier = (top: number, cards: Record<string, Box>, framed = false): TierBox => ({
  label: box(0, top - 40, 100, 16), cards: new Map(Object.entries(cards)), framed,
  body: { left: 0, right: 660, top: framed ? top - 12 : top, bottom: Math.max(...Object.values(cards).map(card => card.bottom)) + (framed ? 12 : 0) },
});
const owner = tier(20, { owner: box(226, 20) });

describe('Team chart lines', () => {
  it('draws one trunk per manager with a stem to each card', () => {
    const row = tier(200, { a: box(6, 200), b: box(446, 200) });
    expect(reportingLines(owner, row, new Map([['a', ['owner']], ['b', ['owner']]])))
      .toEqual(['M 330 120 L 330 184 M 110 184 L 550 184 M 110 184 L 110 200 M 550 184 L 550 200']);
  });

  it('leads one line to a framed row', () => {
    const row = tier(212, { a: box(12, 212), b: box(12, 324) }, true);
    expect(reportingLines(owner, row, new Map([['a', ['owner']], ['b', ['owner']]])))
      .toEqual(['M 330 120 L 330 184 M 330 184 L 330 184 M 330 184 L 330 200']);
  });

  it('separates the trunks of two managers and moves a trunk off the stem of the other', () => {
    const upper = tier(20, { a: box(6, 20), b: box(226, 20) });
    const lower = tier(200, { x: box(226, 200), y: box(446, 200) });
    const [first, second] = reportingLines(upper, lower, new Map([['x', ['a']], ['y', ['b']]]));
    expect(first).toContain('M 110 176 L 330 176');
    expect(second).toContain('M 346 120 L 346 184');
  });

  it('starts at the frame when cards lie below the manager', () => {
    const upper = tier(20, { a: box(12, 20), b: box(12, 132) }, true);
    const lower = tier(300, { x: box(226, 300) });
    expect(reportingLines(upper, lower, new Map([['x', ['a']]]))[0]).toMatch(/^M 330 244 /);
  });

  it('joins two frames with a single line when cards lie below one of the managers', () => {
    const upper = tier(20, { a: box(12, 20), b: box(12, 132) }, true);
    const lower = tier(300, { x: box(12, 300), y: box(12, 412) }, true);
    expect(reportingLines(upper, lower, new Map([['x', ['a']], ['y', ['b']]])))
      .toEqual(['M 330 244 L 330 272 M 330 272 L 330 272 M 330 272 L 330 288']);
  });

  it('draws a relation between free cards and drops one that would cross a card', () => {
    const row = tier(212, { a: box(12, 212), b: box(232, 212), c: box(12, 324) }, true);
    expect(relationLine([owner, row], 'a', 'b')).toBe('M 132 212 L 132 192 M 352 212 L 352 192 M 132 192 L 352 192');
    expect(relationLine([owner, row], 'a', 'c')).toBeNull();
    expect(relationLine([owner, row], 'b', 'missing')).toBeNull();
  });
});

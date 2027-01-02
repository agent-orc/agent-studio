import type { CardPhase, CardPhaseTimes } from '../../../../domain/tasks/card-phase-times.model';
import { spanText, timeView } from './card-time.util';

const START = Date.parse('2026-12-25T08:00:00Z');

/** One span per entry, in hours, without gaps. */
function times(entries: [CardPhase, number][], open = false): CardPhaseTimes {
  let at = START;
  const spans = entries.map(([phase, hours]) => {
    const from = new Date(at).toISOString();
    at += hours * 3_600_000;
    return { phase, from, to: new Date(at).toISOString() };
  });
  const sum = (phase: CardPhase) => entries.filter(entry => entry[0] === phase).reduce((total, entry) => total + entry[1] * 3600, 0);
  return {
    from: spans[0].from, to: spans.at(-1)!.to, open, seconds: entries.reduce((total, entry) => total + entry[1] * 3600, 0), spans,
    totals: (['building', 'review', 'waiting', 'waits-for-you'] as const).map(phase => ({ phase, seconds: sum(phase) })),
  };
}

describe('timeView', () => {
  it('draws one axis: the bars of all rows fill it without gap and overlap', () => {
    const bars = timeView(times([['waiting', 1], ['building', 2], ['review', 1], ['waits-for-you', 20]])).rows
      .flatMap(row => row.bars).sort((a, b) => a.left - b.left);

    expect(bars[0].left).toBe(0);
    bars.slice(1).forEach((bar, index) => expect(bar.left).toBeCloseTo(bars[index].left + bars[index].width, 6));
    expect(bars.at(-1)!.left + bars.at(-1)!.width).toBeCloseTo(100, 6);
  });

  it('shortens only a pause of more than eight hours and keeps its full sum', () => {
    const view = timeView(times([['building', 9], ['waiting', 8], ['building', 1], ['waiting', 40]]));
    const bars = view.rows.flatMap(row => row.bars);

    expect(bars.filter(bar => bar.shortened).map(bar => bar.width)).toHaveLength(1);
    expect(view.shortened).toBe(1);
    expect(view.rows.find(row => row.phase === 'waiting')!.total).toBe('2d');
    expect(bars.find(bar => bar.shortened)!.width).toBeLessThan(10);
  });

  it('puts a day label at its midnight and keeps it away from both ends', () => {
    const view = timeView(times([['building', 120]]));

    expect(view.days.length).toBeGreaterThan(0);
    view.days.forEach(day => {
      const at = new Date(START + day.left / 100 * 120 * 3_600_000);
      expect([at.getHours(), at.getMinutes()]).toEqual([0, 0]);
      expect(day.left).toBeGreaterThan(25);
      expect(day.left).toBeLessThan(60);
    });
  });

  it('draws a card that only waited', () => {
    const view = timeView(times([['waiting', 30]], true));

    expect(view.rows.find(row => row.phase === 'waiting')!.bars[0].width).toBe(100);
    expect(view.note).toBe('1d 6h so far');
    expect(view.end).toBe('now');
  });
});

it('spanText names days from one day on', () => {
  expect([spanText(86_400), spanText(90_000)]).toEqual(['1d', '1d 1h']);
});

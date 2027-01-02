import { describe, expect, it } from 'vitest';
import type { CardDelivery } from '../../../../../models/card-delivery.model';
import { deliveryFixture } from '../testing/delivery.fixture';
import { deliveryEvents, layoutDeliveryChart, textWidth } from './delivery-chart.model';

const MINUTE = 60_000;
const START = Date.parse('2026-12-26T06:00:00Z'); // fixed-date: fixture data
const time = (minutes: number): string => new Date(START + minutes * MINUTE).toISOString();
const now = START + 100_000 * MINUTE;

/** Rounds of 95 minutes: an attempt, a review, a stop after every second review, and a deploy. */
function rounds(count: number): CardDelivery {
  const list = Array.from({ length: count }, (_, index) => index);
  return { ...deliveryFixture(), merge: { at: time(count * 95 + 10) }, lanes: [{ key: 'AGT-1', title: 'x', repair: false,
    attempts: list.map(index => ({ number: index + 1, startedAt: time(index * 95), endedAt: time(index * 95 + 50), status: 'completed' })),
    reviews: list.map(index => ({ number: index + 1, startedAt: time(index * 95 + 52), endedAt: time(index * 95 + 80) })),
    stops: list.filter(index => index % 2 === 1).map(index => ({ at: time(index * 95 + 84), files: ['a', 'b'], moreCards: 0 })) }],
  deploys: { live: false, items: list.map(index => ({ id: `${index}`, name: `${100 + index}`, startedAt: time(index * 95 + 30),
    liveSince: time(index * 95 + 30), outcome: 'succeeded', containsCard: false })) } };
}

describe('layoutDeliveryChart', () => {
  it.each([[1, 500], [3, 500], [12, 500], [1, 1100], [3, 1100], [12, 1100]])('keeps labels apart with %i attempts on %i px', (count, width) => {
    const chart = layoutDeliveryChart(rounds(count), now, width)!;
    const apart = (labels: { from: number; to: number }[]) => {
      const sorted = [...labels].sort((a, b) => a.from - b.from);
      for (const label of sorted) expect(label.from).toBeGreaterThanOrEqual(0);
      for (const label of sorted) expect(label.to).toBeLessThanOrEqual(width);
      sorted.slice(1).forEach((label, index) => expect(label.from).toBeGreaterThanOrEqual(sorted[index].to));
    };
    const box = (from: number, text: string) => ({ from, to: from + textWidth(text) });
    apart(chart.ticks.map(tick => box(tick.labelX, tick.label)));
    apart(chart.marks.filter(mark => mark.kind !== 'deploy' && mark.label).map(mark => box(mark.labelX, mark.label)));
    apart(chart.marks.filter(mark => mark.kind === 'deploy' && mark.label).map(mark => box(mark.labelX, mark.label)));
    expect(chart.marks.find(mark => mark.kind === 'merge')!.label).toMatch(/^Merged /);
    for (const row of chart.rows) {
      apart(row.bars.map(bar => ({ from: bar.x, to: bar.x + bar.width })));
      for (const bar of row.bars) expect(textWidth(bar.label)).toBeLessThanOrEqual(bar.width);
    }
  });

  it('shows the full label, then the number, then nothing', () => {
    const labels = (width: number) => layoutDeliveryChart({ ...rounds(1), merge: null, deploys: null }, now, width)!.rows[0].bars.map(bar => bar.label);
    expect(labels(500)).toEqual(['Attempt 1', 'Review 1']);
    expect(labels(130)).toEqual(['1', '1']);
    expect(labels(50)).toEqual(['', '']);
    expect(layoutDeliveryChart({ ...rounds(1), merge: null, deploys: null }, now, 50)!.rows[0].bars[0].hint).toMatch(/^Attempt 1: /);
  });

  it('shortens only a pause of more than eight hours', () => {
    const pause = (hours: number) => {
      const delivery = rounds(1);
      const from = 190 + 60 * hours;
      delivery.merge = null;
      delivery.deploys = null;
      delivery.lanes[0].attempts.push({ number: 2, startedAt: time(from - 190 + 80), endedAt: time(from), status: 'completed' });
      return layoutDeliveryChart(delivery, now, 1000)!.pauses;
    };
    expect(pause(8)).toEqual([]);
    expect(pause(9)).toMatchObject([{ width: 44, label: '9 h' }]);
    expect(pause(72)).toMatchObject([{ label: '3 d' }]);
  });

  it('draws the merge from the row of the card that brought it and no deploy before the first attempt', () => {
    const chart = layoutDeliveryChart(deliveryFixture({ live: true }), now, 1100)!;
    expect(chart.rows.map(row => row.name)).toEqual(['This card', 'AGT-7015']);
    expect(chart.marks.find(mark => mark.kind === 'merge')?.from).toBe(1);
    expect(chart.marks.filter(mark => mark.kind === 'deploy').map(mark => /Deploy (\d+)/.exec(mark.hint)![1])).toEqual(['140', '141', '142', '143']);
  });

  it('ends a running attempt at the time of the read and draws nothing without an event', () => {
    const delivery: CardDelivery = { ...rounds(1), merge: null, deploys: null };
    delivery.lanes[0] = { ...delivery.lanes[0], reviews: [], attempts: [{ number: 1, startedAt: time(0), status: 'running' }] };
    expect(layoutDeliveryChart(delivery, START + 60 * MINUTE, 500)!.rows[0].bars[0]).toMatchObject({ label: 'Attempt 1', width: 472 });
    delivery.lanes[0].attempts = [];
    expect(layoutDeliveryChart(delivery, now, 500)).toBeNull();
    expect(deliveryEvents(delivery, now)).toEqual([]);
  });
});

describe('deliveryEvents', () => {
  it('lists every event of the chart in order', () => {
    expect(deliveryEvents(deliveryFixture(), now).map(event => `${event.card}: ${event.text}`)).toEqual([
      'This card: Attempt 1', 'This card: Review 1', 'This card: Merge stopped, 1 file', 'develop: Deploy 140', 'develop: Deploy 141',
      'This card: Attempt 2', 'This card: Review 2', 'This card: Merge stopped, 2 files', 'AGT-7015: Attempt 1', 'AGT-7015: Review 1',
      'develop: Deploy 142', 'AGT-7015: Merged']);
  });
});

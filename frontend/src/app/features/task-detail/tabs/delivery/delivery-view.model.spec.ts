import { describe, expect, it } from 'vitest';
import type { CardDelivery } from '../../../../models/card-delivery.model';
import { deliveryFixture } from './testing/delivery.fixture';
import { deliverySteps, deployRows, shortTime, stopRows } from './delivery-view.model';

const steps = (delivery: CardDelivery) => deliverySteps(delivery).map(step => [step.id, step.state, step.detail]);

describe('deliverySteps', () => {
  it('names the card that brought the change and what happens next', () => {
    const delivery = deliveryFixture();
    expect(steps(delivery)).toEqual([
      ['delivered', 'done', shortTime(delivery.deliveredAt!)],
      ['merged', 'done', `${shortTime(delivery.merge!.at!)}, through AGT-7015`],
      ['check', 'now', 'runs before the next deploy'],
      ['live', 'open', 'with the next deploy'],
    ]);
  });

  it('has no finished step for a card that never delivered', () => {
    expect(steps({ ...deliveryFixture(), deliveredAt: null, merge: null, lanes: [] })).toEqual([
      ['delivered', 'now', 'when the agent finishes'], ['merged', 'open', 'after the delivery'],
      ['check', 'open', 'runs before the next deploy'], ['live', 'open', 'after the merge'],
    ]);
  });

  it('finishes every step once the card is live', () => {
    const delivery = deliveryFixture({ live: true });
    expect(deliverySteps(delivery).map(step => step.state)).toEqual(['done', 'done', 'done', 'done']);
    expect(deliverySteps(delivery)[3].detail).toBe(shortTime(delivery.deploys!.items[0].liveSince!));
  });

  it('leaves out what a document card or the project does not have', () => {
    const ids = (delivery: CardDelivery) => deliverySteps(delivery).map(step => step.id);
    expect(ids({ ...deliveryFixture(), document: true })).toEqual(['delivered', 'merged']);
    expect(ids({ ...deliveryFixture(), fullCheck: null })).toEqual(['delivered', 'merged', 'live']);
    expect(ids({ ...deliveryFixture(), deploys: null })).toEqual(['delivered', 'merged', 'check']);
    expect(steps({ ...deliveryFixture(), merge: null, integrationStatus: 'not-applicable' }))
      .toEqual([expect.anything(), ['merged', 'open', 'no files to merge']]);
  });

  it('tells a stopped merge from one that a repair card works on and from one that still waits', () => {
    const delivery = { ...deliveryFixture(), merge: null, integrationStatus: 'conflict-skipped' };
    expect(steps(delivery)[1]).toEqual(['merged', 'now', 'stopped, AGT-7015 repairs it']);
    const alone = { ...delivery, lanes: [delivery.lanes[0]] };
    expect(steps(alone)[1]).toEqual(['merged', 'failed', 'stopped at the merge, 2 files clashed']);
    expect(steps({ ...alone, deliveredAt: '2026-12-28T09:30:00Z' })[1]).toEqual(['merged', 'now', 'waits for the merge']); // fixed-date: fixture data
  });

  it('marks a red full check and a live card without a check', () => {
    const red = deliverySteps({ ...deliveryFixture(), fullCheck: { state: 'red', at: null } });
    expect(red[2]).toMatchObject({ state: 'failed', detail: 'red' });
    expect(deliverySteps({ ...deliveryFixture({ live: true }), fullCheck: { state: 'waiting' } })[2])
      .toMatchObject({ state: 'open', detail: 'no full check recorded' });
  });
});

describe('stopRows', () => {
  it('lists the stops of the card and its repair cards in order', () => {
    const delivery = deliveryFixture();
    delivery.lanes[1].stops.push({ at: '2026-12-28T09:00:00Z', files: null, moreCards: 0 }); // fixed-date: fixture data
    expect(stopRows(delivery).map(row => [row.repairKey, row.files?.length ?? null])).toEqual([[null, 1], [null, 2], ['AGT-7015', null]]);
  });
});

describe('deployRows', () => {
  it('starts with the next deploy and shows four deploys besides', () => {
    const rows = deployRows(deliveryFixture());
    expect(rows.map(row => row.name)).toEqual(['Next', '142', '141', '140', '139']);
    expect(rows[0]).toMatchObject({ mark: 'contains this card', live: '17 changes wait on develop', cards: 17, share: 100 });
    expect(rows[4]).toMatchObject({ check: null, mark: null, switch: '52 s' });
  });

  it('marks the deploy that took the card live, also when it is not among the last four', () => {
    const delivery = deliveryFixture({ live: true });
    const [live, ...others] = delivery.deploys!.items;
    delivery.deploys!.items = [...others, live];
    expect(deployRows(delivery).map(row => [row.name, row.mark])).toEqual([
      ['142', null], ['141', null], ['140', null], ['139', null], ['143', 'contains this card']]);
  });

  it('does not invent a count, a time or a switch', () => {
    const delivery = deliveryFixture();
    delivery.deploys = { live: false, next: { containsCard: false, waiting: null }, items: [{ id: 'a', name: 'a', startedAt: delivery.deliveredAt!,
      outcome: 'rolled-back', containsCard: false }] };
    expect(deployRows(delivery)).toEqual([
      { id: 'next', name: 'Next', mark: null, live: '–', cards: null, share: 0, check: null, switch: '–' },
      { id: 'a', name: 'a', mark: null, live: 'rolled back', cards: null, share: 0, check: null, switch: '–' }]);
  });
});

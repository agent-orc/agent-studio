import type { CardDelivery, CardDeliveryDeploy } from '../../../../../models/card-delivery.model';

// fixed-date: every time below is fixture data.
const at = (time: string, day = 28): string => `2026-12-${day}T${time}:00Z`;

const deploy = (name: string, live: string, cards: number, seconds: number, extra: Partial<CardDeliveryDeploy> = {}): CardDeliveryDeploy => ({
  id: name, name, startedAt: live, liveSince: live, outcome: 'succeeded', cards, fullCheck: 'green', switchSeconds: seconds, containsCard: false, ...extra });

/** Two stops at the merge, then the repair card AGT-7015 brings the delivery to develop. */
export function deliveryFixture(options: { live?: boolean } = {}): CardDelivery {
  const items = [deploy('142', at('11:34'), 9, 41), deploy('141', at('05:41'), 14, 38), deploy('140', at('21:30', 27), 6, 44),
    deploy('139', at('13:40', 27), 11, 52, { fullCheck: null }), deploy('138', at('07:29', 27), 4, 39)];
  return {
    document: false, integrationBranch: 'develop', deliveredAt: at('07:48'), integrationStatus: 'integrated',
    merge: { at: at('11:58'), throughKey: 'AGT-7015' },
    fullCheck: options.live ? { state: 'green', at: at('13:20') } : { state: 'waiting' },
    lanes: [
      { key: 'AGT-7010', title: 'Fixture', repair: false,
        attempts: [{ number: 1, startedAt: at('16:20', 27), endedAt: at('17:35', 27), status: 'completed' },
          { number: 2, startedAt: at('06:55'), endedAt: at('07:48'), status: 'completed' }],
        reviews: [{ number: 1, startedAt: at('17:40', 27), endedAt: at('18:02', 27) }, { number: 2, startedAt: at('07:52'), endedAt: at('08:20') }],
        stops: [{ at: at('18:10', 27), files: ['src/a.cs'], changedBy: ['AGT-6990'], moreCards: 0 },
          { at: at('08:31'), files: ['src/a.cs', 'src/b.cs'], changedBy: ['AGT-7002', 'AGT-6998'], moreCards: 3 }] },
      { key: 'AGT-7015', title: 'Repair', repair: true, stops: [],
        attempts: [{ number: 1, startedAt: at('08:40'), endedAt: at('10:36'), status: 'completed' }],
        reviews: [{ number: 1, startedAt: at('10:41'), endedAt: at('11:22') }] },
    ],
    deploys: options.live
      ? { live: true, liveId: '143', next: null, items: [deploy('143', at('13:52'), 17, 40, { containsCard: true }), ...items] }
      : { live: false, next: { containsCard: true, waiting: 17 }, items },
  };
}

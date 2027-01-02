import type { Page } from '@playwright/test';
import { json, mockDeliveryTab, resource, TASK_ID, waitingDelivery } from './delivery-tab-fixture';

/** A fully mocked card for the Related tab (AGT-5868). It is the card of the Delivery fixture. */
const TITLES = [
  'A host reports its free places every ten seconds',
  'The lease of a run has an owner and an end, and a second host can never take a run that is still at work',
  'Restart of a host',
  'The overview of the hosts shows which runs each of them holds and since when',
  'Logs of a lost run stay readable',
];
const LANES = ['6-completed', '2-ready', '3-progress', '0-backlog', '5-human-review', '7-archive'];

const card = (key: number, index: number, extra: Record<string, unknown> = {}) =>
  ({ key: `AGT-${key}`, title: TITLES[index % TITLES.length], lane: LANES[index % LANES.length], ...extra });
const cards = (count: number, from: number, extra: (index: number) => Record<string, unknown> = () => ({})) =>
  Array.from({ length: count }, (_, index) => card(from + index, index, extra(index)));

export function connections(over: Record<string, unknown> = {}) {
  return {
    integrationBranch: 'develop', neededFirst: cards(2, 6901), buildsOn: cards(7, 7101),
    repairs: [card(7015, 1, { broughtDelivery: true, lane: '6-completed', title: 'Repair: Runner keeps the lease when a host restarts' })],
    others: [card(6850, 2, { relation: 'followUpOf' }), card(7160, 3, { relation: 'related' })],
    sameFiles: { rule: 'stops', busyFiles: 1, cards: cards(14, 6979, index => ({ files: index === 13 ? null : Math.max(1, 9 - index) })) },
    subCards: [], hidden: 1, branch: 'task/agt-7010-delivery', createdAt: '2026-12-27T16:00:00Z',
    dossier: { path: 'docs/runner-lease/index.html', implementationIndex: 1, implementationCount: 4 }, ...over,
  };
}

/** `count` cards on each side, as repair cards and with the same files. */
export const sides = (count: number) => connections({ neededFirst: cards(count, 1000), buildsOn: cards(count, 2000),
  repairs: cards(Math.min(count, 5), 3000, index => ({ broughtDelivery: index === 0 })), others: cards(count, 4000, () => ({ relation: 'supersededBy' })),
  sameFiles: { rule: 'time', busyFiles: 0, cards: cards(count, 5000, () => ({ files: 1 })) }, hidden: 0 });

/** The server of the mocked card keeps its references, so a change shows in the next read. */
export async function mockRelatedTab(page: Page, data: ReturnType<typeof connections>): Promise<void> {
  const info = await mockDeliveryTab(page, waitingDelivery(), {
    goal: { key: 'AGT-G7', milestone: 'M2' } });
  let references: Record<string, unknown[]> = { dependsOn: data.neededFirst.map(item => item.key), relatedTo: [], blockedBy: [], supersedes: [],
    followUpOf: [], raisedFollowUps: [], workbenches: [] };
  const known = new Map(data.neededFirst.map(item => [item.key, item]));
  const api = `**/api/tasks/${TASK_ID}`;
  await page.route(/\/api\/projects\/[^/]+\/goals(\?|$)/, route => json(route, { projectName: 'fixture', folder: 'goals', count: 1, invalid: [],
    items: [{ key: 'AGT-G7', title: 'A run survives every restart' }] }));
  await page.route(`${api}/details/connections**`, route => json(route, resource('connections', { ...data,
    neededFirst: references['dependsOn'].map(key => known.get(String(key)) ?? { key, title: 'Added by hand', lane: '2-ready' }) })));
  await page.route(`${api}/details/overview**`, route => json(route, resource('overview', { decision: null, planningSpawn: null, conceptDossier: null,
    olderBriefDelivery: null, relatedWikiPages: [], creationSource: 'operator', completionClaim: null, parkedBlocker: null, needsInput: null,
    references, waitsOn: null, acceptanceAttemptGap: null })));
  await page.route(`${api}/details/skills**`, route => json(route, resource('skills', { receipts: [] })));
  await page.route(`${api}/dependents**`, route => json(route, data.buildsOn.map(item => ({ sourceKey: item.key, sourceJobId: item.key,
    sourceTitle: item.title, sourceState: item.lane, sourceWatchPath: 'C:/fixtures/delivery-tab', kind: 'dependsOn' }))));
  // The page reads the card again after a saved relation.
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${TASK_ID}(\\?|$)`), route => json(route, { info: { ...info, references } }));
  await page.route(/\/references(\?|$)/, route => {
    references = route.request().postDataJSON();
    return json(route, { references, warnings: [] });
  });
}

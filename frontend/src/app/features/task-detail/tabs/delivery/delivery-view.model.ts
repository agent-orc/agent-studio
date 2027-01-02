import { formatDate } from '@angular/common';
import type { CardDelivery, CardDeliveryDeploy, CardDeliveryStop } from '../../../../models/card-delivery.model';

/** Shown for a value no record holds. */
export const MISSING = '–';

/** `28 Dec, 04:33` in the reader's time. */
export const shortTime = (at: string | number): string => formatDate(at, 'd MMM, HH:mm', 'en-US');

export const cardHref = (key: string): string => `#/tasks/${encodeURIComponent(key)}`;

export const fileCount = (count: number): string => `${count} ${count === 1 ? 'file' : 'files'}`;

/** `done` has happened, `now` is the present step, `failed` needs work, `open` comes later. */
export type DeliveryStepState = 'done' | 'now' | 'failed' | 'open';

export interface DeliveryStep {
  id: 'delivered' | 'merged' | 'check' | 'live';
  label: string;
  state: DeliveryStepState;
  detail: string;
}

/** The last stop over this card and its repair cards. */
function lastStop(delivery: CardDelivery): CardDeliveryStop | null {
  return delivery.lanes.flatMap(lane => lane.stops).sort((a, b) => Date.parse(a.at) - Date.parse(b.at)).at(-1) ?? null;
}

function waitsOnMerge(delivery: CardDelivery): { failed: boolean; detail: string } {
  if (!delivery.deliveredAt) return { failed: false, detail: 'after the delivery' };
  if (delivery.integrationStatus === 'merged-locally') return { failed: false, detail: 'merged, waits for the push' };
  const stop = lastStop(delivery);
  // A stop before the current delivery is answered by it.
  if (!stop || Date.parse(stop.at) < Date.parse(delivery.deliveredAt)) return { failed: false, detail: 'waits for the merge' };
  const repair = delivery.lanes
    .filter(lane => lane.repair && lane.attempts.some(item => Date.parse(item.startedAt) >= Date.parse(stop.at))).at(-1);
  if (repair) return { failed: false, detail: `stopped, ${repair.key} repairs it` };
  return { failed: true, detail: stop.files ? `stopped at the merge, ${fileCount(stop.files.length)} clashed` : 'stopped at the merge' };
}

function checkStep(delivery: CardDelivery): { done: boolean; failed: boolean; detail: string } {
  const check = delivery.fullCheck!;
  if (check.state === 'green') return { done: true, failed: false, detail: check.at ? shortTime(check.at) : MISSING };
  if (check.state === 'red') return { done: false, failed: true, detail: check.at ? `red, ${shortTime(check.at)}` : 'red' };
  if (check.state === 'running') return { done: false, failed: false, detail: 'runs now' };
  // A live card was deployed without a recorded check.
  return { done: false, failed: false, detail: delivery.deploys?.live ? 'no full check recorded' : 'runs before the next deploy' };
}

/** The steps of "Where the change is". Steps the project does not have are left out. */
export function deliverySteps(delivery: CardDelivery): DeliveryStep[] {
  const { merge, deploys } = delivery;
  const nothingToMerge = delivery.integrationStatus === 'not-applicable';
  const steps: (Omit<DeliveryStep, 'state'> & { done: boolean; failed?: boolean })[] = [{
    id: 'delivered', label: 'Delivered', done: !!delivery.deliveredAt || !!merge,
    detail: delivery.deliveredAt ? shortTime(delivery.deliveredAt) : merge ? MISSING : 'when the agent finishes',
  }];
  if (merge) {
    const time = merge.at ? shortTime(merge.at) : MISSING;
    steps.push({ id: 'merged', label: `On ${delivery.integrationBranch}`, done: true,
      detail: merge.throughKey ? `${time}, through ${merge.throughKey}` : time });
  } else if (nothingToMerge) {
    steps.push({ id: 'merged', label: `On ${delivery.integrationBranch}`, done: false, detail: 'no files to merge' });
  } else {
    steps.push({ id: 'merged', label: `On ${delivery.integrationBranch}`, done: false, ...waitsOnMerge(delivery) });
  }
  if (!delivery.document && !nothingToMerge) {
    if (delivery.fullCheck) steps.push({ id: 'check', label: 'Full check', ...checkStep(delivery) });
    if (deploys) {
      const live = deploys.items.find(item => item.id === deploys.liveId);
      steps.push({ id: 'live', label: 'Live', done: deploys.live,
        detail: deploys.live ? (live?.liveSince ? shortTime(live.liveSince) : MISSING) : merge ? 'with the next deploy' : 'after the merge' });
    }
  }
  const present = nothingToMerge || deploys?.live ? -1 : steps.findIndex(step => !step.done);
  return steps.map(({ done, failed, ...step }, index) => ({ ...step,
    state: done ? 'done' : failed ? 'failed' : index === present ? 'now' : 'open' }));
}

export interface DeliveryStopRow extends CardDeliveryStop {
  /** The repair card that stopped, or null for this card. */
  repairKey: string | null;
}

export function stopRows(delivery: CardDelivery): DeliveryStopRow[] {
  return delivery.lanes.flatMap(lane => lane.stops.map(stop => ({ ...stop, repairKey: lane.repair ? lane.key : null })))
    .sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
}

export interface DeliveryDeployRow {
  id: string;
  name: string;
  /** Why the row is marked, or null for a deploy without this card. */
  mark: string | null;
  live: string;
  cards: number | null;
  /** Share of the largest count, 0 to 100. */
  share: number;
  check: CardDeliveryDeploy['fullCheck'] | null;
  switch: string;
}

const SHOWN_BESIDES = 4;

/** "Next" or the deploy with this card, and the last four besides, newest first. */
export function deployRows(delivery: CardDelivery): DeliveryDeployRow[] {
  const deploys = delivery.deploys;
  if (!deploys) return [];
  let besides = 0;
  const shown = deploys.items.filter(item => item.id === deploys.liveId || besides++ < SHOWN_BESIDES);
  const waiting = deploys.next?.waiting ?? null;
  const most = Math.max(1, waiting ?? 0, ...shown.map(item => item.cards ?? 0));
  const rows: DeliveryDeployRow[] = shown.map(item => ({
    id: item.id, name: item.name, mark: item.containsCard ? 'contains this card' : null,
    live: item.liveSince ? shortTime(item.liveSince) : item.outcome === 'rolled-back' ? 'rolled back' : MISSING,
    cards: item.cards ?? null, share: 100 * (item.cards ?? 0) / most, check: item.fullCheck ?? null,
    switch: item.switchSeconds == null ? MISSING : `${item.switchSeconds} s`,
  }));
  if (!deploys.next) return rows;
  return [{ id: 'next', name: 'Next', mark: deploys.next.containsCard ? 'contains this card' : null,
    live: waiting === null ? MISSING : `${waiting} ${waiting === 1 ? 'change waits' : 'changes wait'} on ${delivery.integrationBranch}`,
    cards: waiting, share: 100 * (waiting ?? 0) / most, check: null, switch: MISSING }, ...rows];
}

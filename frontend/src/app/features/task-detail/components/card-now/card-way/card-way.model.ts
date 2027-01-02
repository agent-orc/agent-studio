import type { CardFiguresView } from '../../../../../models/card-figures.model';
import { TaskState, type TaskInfo } from '../../../../../models/task.model';
import { formatDayTime } from '../../../../../services/format.util';
import type { CardNow } from '../card-now.model';

/** `done` has happened, `now` is where the card is, `open` comes later. */
type CardWayState = 'done' | 'now' | 'open';

export interface CardWayStep {
  id: 'brief' | 'build' | 'review' | 'merge' | 'accept' | 'live';
  label: string;
  state: CardWayState;
  /** Who acts at the present step, else what is known about the step. */
  note: string | null;
}

const LABELS: Readonly<Record<CardWayStep['id'], string>> = {
  brief: 'Brief', build: 'Build', review: 'Review', merge: 'Merge', accept: 'Accept', live: 'Live',
};

/** The step a lane stands for. Every other lane comes before the first run. */
const LANE_STEP: Readonly<Record<string, CardWayStep['id']>> = {
  [TaskState.Ready]: 'build', [TaskState.Progress]: 'build', [TaskState.FailedPickup]: 'build', [TaskState.CodeNotComplete]: 'build',
  [TaskState.AutoReview]: 'review', [TaskState.HumanReview]: 'accept', [TaskState.Completed]: 'live', [TaskState.Archive]: 'live',
};

/**
 * The way of the card from its brief until it is live. A step behind the card has a tick only when it
 * happened: a card that was accepted without a merge shows no tick at Merge.
 */
export function cardWay(info: TaskInfo, now: CardNow, figures: CardFiguresView | null): CardWayStep[] {
  const delivery = figures?.delivery ?? null;
  const rounds = info.reviewProjection?.rounds ?? 0;
  const merged = delivery?.state === 'merged' || delivery?.state === 'live' || info.integration?.status === 'integrated';
  const mergeSettled = merged || delivery?.nothingToMerge === true || info.integration?.status === 'not-applicable';
  const built = (info.commits?.length ?? 0) > 0 || !!info.commit || rounds > 0 || (delivery != null && delivery.state !== 'none');
  const settled = info.state === TaskState.Completed || info.state === TaskState.Archive;

  const ids: CardWayStep['id'][] = ['brief', 'build', 'review', 'merge', 'accept'];
  if (delivery?.deploys) ids.push('live');
  const present = presentStep(info, now, { built, reviewed: rounds > 0, mergeSettled });
  const at = ids.indexOf(present);
  const happened: Readonly<Record<CardWayStep['id'], boolean>> = {
    brief: true, build: built || info.state === TaskState.HumanReview, review: rounds > 0 || mergeSettled || info.state === TaskState.HumanReview,
    merge: mergeSettled, accept: info.state === TaskState.Completed || (settled && mergeSettled), live: delivery?.state === 'live',
  };
  const notes: Partial<Record<CardWayStep['id'], string>> = {
    ...(rounds > 1 ? { review: 'Checked again' } : {}),
    ...(merged && delivery?.since && delivery.state === 'merged' ? { merge: formatDayTime(delivery.since) }
      : delivery?.nothingToMerge ? { merge: 'Nothing to merge' } : {}),
    ...(delivery?.state === 'live' ? { live: delivery.since ? formatDayTime(delivery.since) : undefined } : merged ? { live: 'With the next deploy' } : {}),
  };
  // A later step keeps no note of an earlier round. Live tells what comes after the decision.
  const upcoming = (id: CardWayStep['id']) => id === 'live' && present === 'accept';
  return ids.map((id, index) => {
    const ahead = at >= 0 && index > at;
    const done = !ahead && happened[id] && (index !== at || settled);
    const isPresent = index === at && !done;
    return { id, label: LABELS[id], state: done ? 'done' : isPresent ? 'now' : 'open',
      note: isPresent ? (id === 'live' ? notes.live ?? null : id === 'merge' ? 'Studio' : now.who) : done || upcoming(id) ? notes[id] ?? null : null };
  });
}

function presentStep(info: TaskInfo, now: CardNow, done: { built: boolean; reviewed: boolean; mergeSettled: boolean }): CardWayStep['id'] {
  if (now.kind === 'missing' && now.action === 'brief') return 'brief';
  if (now.kind === 'working') return 'build';
  if (info.state === TaskState.Escalated) return done.mergeSettled ? 'accept' : done.reviewed ? 'review' : 'build';
  // The review is over and the merge is the work that is left.
  if (info.state === TaskState.AutoReview && info.liveStatus?.queue?.state === 'integration') return 'merge';
  if (info.state === TaskState.HumanReview && !done.mergeSettled && info.integration?.status) return 'merge';
  return LANE_STEP[info.state] ?? 'brief';
}

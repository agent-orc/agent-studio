import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { holdHeadline } from '../../../../components/task-live-status/task-live-status.util';
import { decisionBlockers, isDecisionCard, isDecisionOpen } from '../../../../models/decision-card-presentation';
import { visibleParkedBlocker } from '../../../../models/parked-blocker-presentation';
import { runnerWaitCode, runnerWaitHeadline } from '../../../../models/ready-wait-reason';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { formatDayTime, stateLabel } from '../../../../services/format.util';

type CardNowKind = 'working' | 'settled' | 'stopped' | 'missing' | 'decide' | 'reviewing' | 'ready' | 'planned';

/** `decide` offers Accept and Send back, `run` and `stop` the coding run, `brief` the gaps of the brief. */
type CardNowAction = 'decide' | 'run' | 'stop' | 'brief';

export interface CardNowInput {
  info: TaskInfo;
  /** A coding run is active, here or on another host. */
  running: boolean;
  /** An escalation waits for a person, in its own lane or in Human Review. */
  escalated: boolean;
  /** Where the change is; null until the figures are read. */
  delivery: { state: 'none' | 'delivered' | 'merged' | 'live'; since: string | null; deploys: boolean } | null;
}

/** What happens with a card now and who has to act (AGT-5867). */
export interface CardNow {
  kind: CardNowKind;
  /** The state in the head of the page. */
  label: string;
  labelTone: StatusTone;
  /** The headline of the panel. */
  headline: string;
  sentences: readonly string[];
  tone: StatusTone;
  /** The person has to act, so the panel has the attention surface. */
  needsPerson: boolean;
  /** Who acts next, in one word. */
  who: string;
  /** Since when the card is in this state. */
  since: string | null;
  action: CardNowAction | null;
}

type Facts = Pick<CardNow, 'kind' | 'headline' | 'who'> & Partial<CardNow>;

/** The lanes before the first run, where a gap in the brief still stops the card. */
const PLANNED: Readonly<Record<string, string>> = {
  [TaskState.Backlog]: 'In the backlog',
  [TaskState.Preparation]: 'In preparation',
  [TaskState.OrchestratorPrep]: 'The brief is being prepared',
};

/**
 * The one state of a card, for the head and for Overview. The order is the one the page always had: an active
 * run leads, acceptance settles everything before it, then what stopped the card, then what it waits for.
 */
export function cardNow({ info, running, escalated, delivery }: CardNowInput): CardNow {
  const state = (facts: Facts): CardNow => ({
    label: stateLabel(info.state), labelTone: facts.needsPerson && facts.kind !== 'decide' ? 'warning' : 'info',
    sentences: [], tone: facts.needsPerson ? 'warning' : 'neutral', needsPerson: false, since: info.enteredLaneAt ?? null, action: null, ...facts,
  });
  // A card in Human Review keeps its decision, whatever else is open.
  const person = { needsPerson: true, who: 'You', action: info.state === TaskState.HumanReview ? 'decide' as const : null };

  if (running && info.state !== TaskState.AutoReview) {
    return state({ kind: 'working', headline: 'The agent works', sentences: ['The review starts when the run is done.'], who: 'Agent', tone: 'running', action: 'stop',
      since: info.execution?.startedAt ?? info.enteredLaneAt ?? null });
  }
  if (info.state === TaskState.Completed || info.state === TaskState.Archive) return settled(state, info, delivery);

  const park = visibleParkedBlocker(info);
  if (park) {
    // The notice inside the panel gives the reason in full.
    return state({ ...person, kind: 'stopped', label: 'Parked', headline: park.question ?? `Stopped: ${park.blockerLabel}`,
      sentences: ['The work goes on when this is solved.'], since: park.parkedAt });
  }
  if (escalated) {
    return state({ ...person, kind: 'stopped', headline: escalationHeadline(info),
      sentences: ['Studio stopped the work and waits for your decision.'] });
  }
  const blockers = decisionBlockers(info);
  if (blockers.length > 0) {
    return state({ ...person, kind: 'missing', label: 'Blocked',
      headline: `${blockers.length === 1 ? 'A decision is' : 'Decisions are'} missing: ${blockers.join(', ')}`, sentences: ['The work goes on after the decision.'] });
  }
  if (info.needsInput) {
    return state({ ...person, kind: 'missing', label: 'Needs input', headline: answerQueued(info) ? 'Your answer waits for the next run' : 'The agent needs your answer',
      sentences: ['The work goes on with your answer.'] });
  }
  if (isDecisionCard(info) && isDecisionOpen(info.decision)) {
    return state({ ...person, action: null, kind: 'missing', label: 'Decision', headline: 'Your choice is missing', sentences: ['Choose one of the options below.'] });
  }
  const design = info.designDecisions?.find(decision => decision.blocksAcceptance);
  if (design) {
    return state({ ...person, kind: 'missing', label: info.state === TaskState.HumanReview ? 'Design decision' : stateLabel(info.state),
      headline: 'Your design decision is missing', sentences: [design.message] });
  }
  const planned = PLANNED[info.state];
  if (info.briefCheck?.status === 'findings' && (planned || info.state === TaskState.Ready)) {
    const gaps = info.briefCheck.findings?.length ?? info.briefCheck.findingCount ?? null;
    return state({ ...person, kind: 'missing', action: 'brief',
      headline: gaps === null ? 'The brief has gaps' : `The brief has ${gaps} ${gaps === 1 ? 'gap' : 'gaps'}`,
      sentences: ['The card starts after the brief is complete or released.'] });
  }

  switch (info.state) {
    case TaskState.HumanReview:
      return state({ ...person, kind: 'decide', label: 'You decide: accept or send back', headline: 'You decide: accept or send back',
        sentences: ['Accept closes the card. Send back starts another round with your text.'] });
    case TaskState.AutoReview:
      return state({ kind: 'reviewing', headline: 'The review runs', sentences: ['After it you decide, or the agent gets the card back.'], who: 'Review', tone: 'running' });
    case TaskState.CodeNotComplete:
      return state({ ...person, kind: 'stopped', headline: 'The agent stopped before the work was complete', sentences: ['Start another round or close the card.'] });
    case TaskState.FailedPickup:
      return state({ ...person, kind: 'stopped', headline: 'No host could start this card', sentences: ['Check the hosts, then start the card again.'] });
    case TaskState.Progress:
      return state({ kind: 'working', headline: 'The agent is between two runs', sentences: ['No run is active now.'], who: 'Agent', action: 'run' });
    case TaskState.Ready:
      return state({ kind: 'ready', headline: readyHeadline(info),
        sentences: info.pickupHold ? [] : ['It starts on its own after that.'], who: 'Host', action: 'run' });
    default:
      return state({ kind: 'planned', headline: planned ?? stateLabel(info.state),
        sentences: ['The work starts after the card is in Ready.'], who: info.state === TaskState.OrchestratorPrep ? 'Studio' : 'You' });
  }
}

function settled(state: (facts: Facts) => CardNow, info: TaskInfo, delivery: CardNowInput['delivery']): CardNow {
  const archived = info.state === TaskState.Archive;
  const live = delivery?.state === 'live';
  const next = !archived && delivery?.state === 'merged' && delivery.deploys;
  return state({
    kind: 'settled', sentences: archived ? [] : ['Nothing is left for you to do.'], tone: 'success', labelTone: archived ? 'info' : 'success', who: 'Deploy',
    headline: live ? (delivery.since ? `Live since ${formatDayTime(delivery.since)}` : 'Live')
      : next ? 'Accepted, goes live with the next deploy' : archived ? 'Archived' : stateLabel(info.state),
  });
}

const answerQueued = (info: TaskInfo): boolean => info.pendingIntent?.mode === 'steer' && !!info.pendingIntent.prompt?.trim();

/** The review's own objection when it names one, else that it found no result a person could accept. */
function escalationHeadline(info: TaskInfo): string {
  const objection = info.reviewProjection?.blockingAspects?.[0]?.aspect?.replace(/^aspect-/, '').replaceAll('-', ' ');
  return objection ? `Stopped by the review: ${objection}` : 'Stopped: the card needs your decision';
}

/** What a Ready card waits for, in the order of the Ready lane. */
function readyHeadline(info: TaskInfo): string {
  const needed = (info.waitsOn?.items ?? []).filter(item => !item.fulfilled).map(item => item.key);
  if (info.waitsOn?.blocked && needed.length > 0) return `Waits for ${needed.join(', ')}`;
  if (info.pickupHold) return holdHeadline(info.pickupHold.mechanism, info.pickupHold.reason);
  const code = runnerWaitCode(info.liveStatus?.queue);
  return code && code !== 'slots-full' ? runnerWaitHeadline(code) : 'Waits for a free place';
}

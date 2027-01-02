import type { AuthUser } from '../../../../services/auth.service';
import { TIMELINE_KIND, type TaskTimelineEvent } from '../../../../domain/tasks/task-timeline-event';
import {
  timelineDetailEntries, timelineEventReason, timelineEventSummary, timelineEventTitle,
} from '../../../../models/task-timeline-presentation';
import type { CliOutputLine } from '../../../../models/task.model';
import { laneName } from '../../../../models/lane-presentation';
import { formatDayTime } from '../../../../services/format.util';
import { buildChatMessages, parseActivityLog } from '../activity-log.parser';
import { spanText } from './card-time.util';

/** Each level shows its own rows and those of the levels before it. */
export type EventLevel = 'important' | 'steps' | 'everything';

export interface CardEvent {
  id: string;
  at: number;
  time: string;
  day: string;
  level: EventLevel;
  who: string;
  sentence: string;
  /** Text that the opened row shows, one line each; empty when the sentence says it all. */
  more: string[];
}

export interface CardEventDay { day: string; events: CardEvent[]; }

const LEVELS: readonly EventLevel[] = ['important', 'steps', 'everything'];
/** A longer sentence moves into the opened row. */
const SENTENCE_LENGTH = 160;

const BRIEF_CHECK: ReadonlySet<string> = new Set([
  TIMELINE_KIND.briefCheckPassed, TIMELINE_KIND.briefCheckFindings, TIMELINE_KIND.briefCheckUnavailable,
  TIMELINE_KIND.briefCheckReleased, TIMELINE_KIND.briefCheckSkipped,
]);
const REVIEW: ReadonlySet<string> = new Set([
  TIMELINE_KIND.orchestratorVerdictAccepted, TIMELINE_KIND.qualityLoopReopened, TIMELINE_KIND.postStepStarted,
  TIMELINE_KIND.postStepFinished, TIMELINE_KIND.postAcceptanceReviewReportRecorded, TIMELINE_KIND.contentReviewRequested,
]);
/** Creation, brief check, end of an attempt, review result, stop, acceptance and deploy. */
const IMPORTANT: ReadonlySet<string> = new Set([
  ...BRIEF_CHECK, TIMELINE_KIND.promptCreated,
  TIMELINE_KIND.agentRunFinished, TIMELINE_KIND.runLostAcrossRestart,
  TIMELINE_KIND.orchestratorVerdictAccepted, TIMELINE_KIND.qualityLoopReopened, TIMELINE_KIND.postAcceptanceReviewReportRecorded,
  TIMELINE_KIND.orchestratorEscalated, TIMELINE_KIND.readOnlyContainmentViolation, TIMELINE_KIND.mergeStopped, TIMELINE_KIND.integrationWithdrawn,
  TIMELINE_KIND.humanReviewDecided, TIMELINE_KIND.operatorRequeued,
  TIMELINE_KIND.completionContentRefused, TIMELINE_KIND.completionContentOverridden, TIMELINE_KIND.externalCompletion,
  TIMELINE_KIND.mergedIn, TIMELINE_KIND.taskReleased,
]);
const STEPS: ReadonlySet<string> = new Set([
  TIMELINE_KIND.agentRunStarted, TIMELINE_KIND.preStepFinished, TIMELINE_KIND.postStepFinished, TIMELINE_KIND.laneChanged,
  TIMELINE_KIND.orchestratorSteered, TIMELINE_KIND.followUpConsumed, TIMELINE_KIND.runContinuedAfterRestart,
  TIMELINE_KIND.briefChanged, TIMELINE_KIND.taskSpawned, TIMELINE_KIND.contentReviewRequested,
]);

/** The ledger of the card and the agent's own steps from its log, newest first. */
export function cardEvents(
  timeline: readonly TaskTimelineEvent[], log: readonly CliOutputLine[], user: Pick<AuthUser, 'id' | 'username' | 'displayName'> | null,
): CardEvent[] {
  const ledger = timeline.map((event, index) => row(`ledger-${index}`, event.ts, ledgerLevel(event), whoOf(event, user), ...textOf(event)));
  const steps = buildChatMessages(parseActivityLog([...log])).map(message => {
    const agent = message.role === 'agent' || message.role === 'tool';
    const body = message.body.map(line => line.text.trim()).filter(Boolean);
    const sentence = [message.title, message.subtitle].map(text => text.trim()).filter(Boolean).join(': ') || body[0] || message.kindLabel;
    const person = message.role === 'user';
    return row(message.id, message.timestamp, agent ? 'steps' : person ? 'important' : 'everything',
      agent ? 'Agent' : person ? 'You' : 'Studio', sentence, body.length === 1 && body[0] === sentence ? [] : body);
  });
  return [...ledger, ...steps].filter(event => !Number.isNaN(event.at))
    .map((event, index) => ({ event, index }))
    .sort((a, b) => b.event.at - a.event.at || b.index - a.index).map(item => item.event);
}

export function eventsAt(events: readonly CardEvent[], level: EventLevel): CardEvent[] {
  return events.filter(event => LEVELS.indexOf(event.level) <= LEVELS.indexOf(level));
}

export function byDay(events: readonly CardEvent[]): CardEventDay[] {
  const days: CardEventDay[] = [];
  for (const event of events) {
    const last = days.at(-1);
    if (last?.day === event.day) last.events.push(event);
    else days.push({ day: event.day, events: [event] });
  }
  return days;
}

function row(id: string, ts: string, level: EventLevel, who: string, sentence: string, more: string[]): CardEvent {
  const [day, time = '–'] = formatDayTime(ts).split(', ');
  const long = sentence.length > SENTENCE_LENGTH;
  return {
    id, at: Date.parse(ts), day, time, level, who,
    sentence: long ? `${sentence.slice(0, SENTENCE_LENGTH).trimEnd()}…` : sentence,
    more: long ? [sentence, ...more] : more,
  };
}

function ledgerLevel(event: TaskTimelineEvent): EventLevel {
  const accepted = event.kind === TIMELINE_KIND.laneChanged && event.details?.['to'] === '6-completed';
  if (IMPORTANT.has(event.kind) || accepted || event.kind.includes('deploy')) return 'important';
  if (event.kind === TIMELINE_KIND.laneChanged && isPerson(event.actor)) return 'important';
  return STEPS.has(event.kind) ? 'steps' : 'everything';
}

const isPerson = (actor: string) => actor === 'human' || actor.startsWith('human:');

function whoOf(event: TaskTimelineEvent, user: Pick<AuthUser, 'id' | 'username' | 'displayName'> | null): string {
  if (isPerson(event.actor)) {
    const name = event.actor.slice('human:'.length).trim();
    // A Studio without accounts has one person: the reader.
    return !name || !user || [user.id, user.username, user.displayName].some(own => own.toLowerCase() === name.toLowerCase()) ? 'You' : name;
  }
  if (BRIEF_CHECK.has(event.kind)) return 'Brief check';
  if (REVIEW.has(event.kind)) return 'Review';
  return event.actor === 'agent' ? 'Agent' : 'Studio';
}

function textOf(event: TaskTimelineEvent): [sentence: string, more: string[]] {
  const reason = timelineEventReason(event);
  const details = timelineDetailEntries(event);
  const gap = event.details?.['gap']?.trim();
  const from = event.details?.['from'];
  const to = event.details?.['to'];
  const moved = event.kind === TIMELINE_KIND.laneChanged && from && to;
  const summary = moved ? null : timelineEventSummary(event);
  const title = moved ? `Moved from ${laneName(from)} to ${laneName(to)}` : runEnd(event) ?? timelineEventTitle(event);
  const more = [
    ...(gap && !summary?.includes(gap) ? [gap] : []),
    ...(reason ? [reason] : []),
    ...(findingsText(event.details?.['findings'])),
    ...details.map(entry => `${entry.label}: ${entry.value}`),
  ];
  return [summary ? joined(title, summary) : title, [...new Set(more)]];
}

/** `Run completed after 1h 45m`; null for another event or an older record without the two facts. */
function runEnd(event: TaskTimelineEvent): string | null {
  if (event.kind !== TIMELINE_KIND.agentRunFinished) return null;
  const status = event.details?.['status']?.trim();
  const seconds = Number(event.details?.['durationSeconds']);
  return status && seconds > 0 ? `Run ${status} after ${spanText(seconds)}` : null;
}

/** A summary that begins like its title says both. */
function joined(title: string, summary: string): string {
  const first = (text: string) => text.toLowerCase().match(/^[a-z-]+/)?.[0];
  return first(title) === first(summary) ? summary : `${title}: ${summary}`;
}

/** Findings are prose, or JSON whose cards the Team tab shows. */
function findingsText(findings: string | undefined): string[] {
  const text = findings?.trim();
  return !text || text.startsWith('[') || text.startsWith('{') ? [] : [text];
}

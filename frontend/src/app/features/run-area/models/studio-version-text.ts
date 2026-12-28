import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { usageTimeZone, formatInZone } from '../../../services/usage-time.util';
import { formatSeconds } from './run-figures';
import type { NextStudioVersion, StudioOwnerFact, StudioVersionSnapshot } from './run-sources';
import { failedPhase, serverSwitched, wayBackReason, type StudioAttempt, type StudioPageState, type StudioSubject } from './studio-version';

/** AGT-5538: the sentences of the Studio version page. */

export interface StudioNotice {
  readonly tone: 'neutral' | 'warn' | 'danger';
  readonly title: string;
  readonly text: string;
}

export const REFUSAL_CONSEQUENCE = 'If you refuse it, the next version contains the same changes unless a card takes them out.';

const STATE: Record<StudioPageState, readonly [StatusTone, string]> = {
  nothing: ['neutral', 'Nothing prepared'], running: ['running', 'Running'], silent: ['warning', 'No report'],
  ready: ['success', 'Ready to switch'], waits: ['neutral', 'Waits'], hold: ['warning', 'On hold'],
  refused: ['neutral', 'Refused'], owner: ['warning', 'Waits for the Owner'], 'went-back': ['danger', 'Went back'],
  'no-check-result': ['warning', 'No result of the check'], stopped: ['warning', 'Stopped'],
};

export function stateLabel(state: StudioPageState): { tone: StatusTone; label: string } {
  const [tone, label] = STATE[state];
  return { tone, label };
}

/** `Mon 28 Dec, 13:31` in the time zone of the installation; empty without a time. */
export function zoneTime(iso: string | null | undefined, timeZone: string): string {
  const at = iso ? new Date(iso) : null;
  return at && !Number.isNaN(at.getTime()) ? formatInZone(at, usageTimeZone(timeZone)) : '';
}

export function holdNotice({ settings, decision }: StudioVersionSnapshot): StudioNotice | null {
  const { hold, timeZone } = settings;
  const effect = 'Preparation goes on, but no prepared version is switched. A switch that already runs is finished or taken back.';
  if (hold.on) {
    const by = hold.byName || hold.by;
    const since = zoneTime(hold.atUtc, timeZone);
    return { tone: 'warn', title: 'New versions are on hold', text: [
      by || since ? `Held${by ? ` by ${by}` : ''}${since ? ` since ${since}` : ''}.` : '',
      hold.reason ? `Reason: ${sentence(hold.reason)}` : '', effect,
    ].filter(Boolean).join(' ') };
  }
  if (decision?.reason === 'two-ways-back') {
    return { tone: 'warn', title: 'New versions are on hold', text: `Studio went back to an old version twice within 24 hours. ${effect}` };
  }
  if (decision?.reason === 'hold') {
    return { tone: 'warn', title: 'New versions are on hold', text: `An operator holds them with a file on the Studio server and must remove it there. ${effect}` };
  }
  return null;
}

/** What happened or what the Owner has to know first; null when the state label says enough. */
export function subjectNotice(subject: StudioSubject, snapshot: StudioVersionSnapshot): StudioNotice | null {
  const { attempt, next } = subject;
  const zone = snapshot.settings.timeZone;
  switch (subject.state) {
    case 'nothing':
      return { tone: 'neutral', title: 'No version is prepared', text: 'The next version appears here with its cards when the deploy service has prepared it.' };
    case 'owner':
      return { tone: 'warn', title: snapshot.canWrite ? 'This version waits for you' : 'This version waits for the Owner',
        text: `${ownerReasons(snapshot.decision?.facts ?? [])} Without a start by the Owner this version does not go live.` };
    case 'silent':
      return { tone: 'warn', title: 'The deploy service stopped reporting',
        text: `${attempt?.lastReportAtUtc ? `The last report came ${zoneTime(attempt.lastReportAtUtc, zone)}. ` : ''}The result of this try is not known.` };
    case 'went-back':
      return { tone: 'danger', title: 'Studio went back to the old version', text: wentBackText(attempt!) };
    case 'no-check-result':
      return { tone: 'warn', title: 'The full check gave no result', text: 'A version without a green check does not go live. The live version stays.' };
    case 'stopped': {
      const phase = failedPhase(attempt!);
      return serverSwitched(attempt!)
        ? { tone: 'warn', title: 'The last version is only partly in place', text: `The server switched.${phase ? ` The step “${phase}” failed.` : ''}` }
        : { tone: 'warn', title: 'The last try stopped before the switch', text: `${phase === 'Full check' ? 'The full check was red.' : phase ? `The step “${phase}” failed.` : 'No step reports the cause.'} The live version stays.` };
    }
    case 'waits':
      return { tone: 'neutral', title: 'This version waits', text: waitText(snapshot) };
    case 'ready':
      return next?.start ? { tone: 'neutral', title: `Started by ${next.start.byName || next.start.by}`,
        text: `Recorded ${zoneTime(next.start.atUtc, zone)}. The deploy service reads it when it asks the next time.` } : null;
    default: return null;
  }
}

function wentBackText(attempt: StudioAttempt): string {
  const reason = wayBackReason(attempt);
  const phase = failedPhase(attempt);
  return [
    reason ? sentence(reason) : phase ? `The step “${phase}” failed.` : 'The record names no cause.',
    attempt.outageSeconds ? `Studio was not reachable for ${formatSeconds(attempt.outageSeconds)}.` : '',
    'The way back does not change stored data. You do not have to do anything.',
  ].filter(Boolean).join(' ');
}

function waitText({ settings, decision }: StudioVersionSnapshot): string {
  const earliest = decision?.earliestUtc ? ` The earliest switch is ${zoneTime(decision.earliestUtc, settings.timeZone)}.` : '';
  switch (decision?.reason) {
    case 'versions-per-day': return `The limit of ${settings.versionsPerDay} versions for today is reached.${earliest}`;
    case 'distance': return `The last version went live less than ${settings.distanceHours} hours ago.${earliest}`;
    case 'quiet-time': return `No version is switched during the quiet time from ${settings.quietFrom} to ${settings.quietUntil}.${earliest}`;
    case 'two-ways-back': return 'The hold must end first.';
    default: return `The deploy service cannot switch it now.${earliest}`;
  }
}

const OWNER_REASON: Record<string, string> = {
  'stored-data': 'It changes how Studio stores data.', roles: 'It changes who may do what.', 'sign-in': 'It changes the sign-in.',
  'server-setup': 'It changes the setup of the server.', 'no-way-back': 'The way back to the live version is not proven.',
  cards: 'Studio cannot read all cards of this version.',
};

function ownerReasons(facts: readonly StudioOwnerFact[]): string {
  const rules = [...new Set(facts.map(fact => fact.rule))].filter(rule => rule !== 'card');
  const cards = facts.filter(fact => fact.rule === 'card').map(fact => fact.subject);
  return [...rules.map(rule => OWNER_REASON[rule] ?? `It needs the Owner because of “${rule}”.`),
    cards.length ? `${cards.join(', ')} ${cards.length === 1 ? 'asks' : 'ask'} for the Owner.` : ''].filter(Boolean).join(' ');
}

export interface StudioFactRow { readonly label: string; readonly value: string }

/** What the version means for the Owner. Changes are known only for the stored next version. */
export function yourPart(subject: StudioSubject, snapshot: StudioVersionSnapshot): StudioFactRow[] {
  const { settings, decision } = snapshot;
  const rows: StudioFactRow[] = [{ label: 'To do', value: subject.state === 'owner'
    ? snapshot.canWrite ? 'Start this version, or leave it.' : 'Nothing. The Owner decides.'
    : subject.commit && !['went-back', 'stopped', 'no-check-result'].includes(subject.state) ? 'Nothing. Reload open tabs after the switch.' : 'Nothing.' }];
  if (subject.next) rows.push(...changeRows(subject.next));
  if (decision?.earliestUtc && subject.state === 'waits') rows.push({ label: 'Earliest switch', value: zoneTime(decision.earliestUtc, settings.timeZone) });
  const quiet = settings.quietFrom === settings.quietUntil ? '' : ` None from ${settings.quietFrom} to ${settings.quietUntil}.`;
  rows.push({ label: 'Limits', value: `At most ${settings.versionsPerDay} versions a day, ${settings.distanceHours} h apart.${quiet}` });
  return rows;
}

function changeRows(next: NextStudioVersion): StudioFactRow[] {
  const value = (...rules: string[]) => {
    const facts = next.ownerFacts.filter(fact => rules.includes(fact.rule));
    if (!facts.length) return 'Unchanged';
    // The deploy service counts a value that it cannot read as changed.
    return facts.every(fact => fact.old == null || fact.new == null) ? 'Could not be compared, counts as changed' : 'Changes';
  };
  return [
    { label: 'Stored data', value: value('stored-data') },
    { label: 'Rights, sign-in', value: value('roles', 'sign-in') },
    { label: 'Server setup', value: value('server-setup') },
    { label: 'Way back', value: next.ownerFacts.some(fact => fact.rule === 'no-way-back') ? 'Not proven' : 'Possible, tried on a copy' },
  ];
}

export interface StudioHistoryRow {
  readonly id: string;
  readonly when: string;
  readonly version: string | null;
  readonly commit: string;
  readonly tone: StatusTone;
  readonly result: string;
  readonly text: string;
  readonly cards: number | null;
  readonly outage: string | null;
  readonly duration: string | null;
}

export function historyRow(attempt: StudioAttempt, liveCommit: string | null, timeZone: string): StudioHistoryRow {
  const [tone, result, text] = historyResult(attempt, liveCommit);
  const seconds = attempt.endedAtUtc ? Math.round((Date.parse(attempt.endedAtUtc) - Date.parse(attempt.startedAtUtc)) / 1000) : null;
  return {
    id: attempt.id, when: zoneTime(attempt.startedAtUtc, timeZone), version: attempt.version, commit: attempt.commit, tone, result, text,
    cards: attempt.hostsOnly ? null : attempt.cards?.length ?? null,
    outage: attempt.outageSeconds === null ? null : formatSeconds(attempt.outageSeconds),
    duration: seconds === null ? null : formatSeconds(seconds),
  };
}

function historyResult(attempt: StudioAttempt, liveCommit: string | null): [StatusTone, string, string] {
  const phase = failedPhase(attempt);
  const failed = phase ? `The step “${phase}” failed.` : '';
  if (attempt.outcome === 'running') return ['running', 'Running', attempt.hostsOnly ? 'The hosts change to the live version.' : ''];
  if (attempt.hostsOnly) return attempt.outcome === 'succeeded'
    ? ['neutral', 'Hosts followed', 'The hosts changed to the live version.'] : ['warning', 'Hosts incomplete', failed];
  switch (attempt.outcome) {
    case 'succeeded': return attempt.commit.toLowerCase() === liveCommit?.toLowerCase()
      ? ['success', 'Live', 'The server runs this version.'] : ['neutral', 'Was live', 'A later version replaced it.'];
    case 'rolled-back': { const reason = wayBackReason(attempt); return ['danger', 'Went back', reason ? sentence(reason) : failed]; }
    case 'stopped-before-switch': case 'failed': case 'partial':
      return serverSwitched(attempt) ? ['warning', 'Partly done', failed] : ['neutral', 'Not started', `${failed || 'The try ended before the switch.'} The live version stayed.`];
    default: return ['neutral', 'No result reported', 'The try did not report its end.'];
  }
}

function sentence(text: string): string {
  return /[.!?]$/.test(text.trim()) ? text.trim() : `${text.trim()}.`;
}

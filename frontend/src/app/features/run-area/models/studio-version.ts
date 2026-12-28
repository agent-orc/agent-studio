import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { median } from './run-figures';
import type { NextStudioVersion, RunDeployRecord, RunDeployStep, StudioInstance, StudioVersionSnapshot } from './run-sources';

/**
 * AGT-5538: what the Studio version page shows, derived from the stored
 * version state, the deploy records and the run reports. A time or a result
 * that no source reports stays null, so the page never states a guess.
 */

/** One try to put a version live, from its run report or its deploy record. */
export interface StudioAttempt {
  readonly id: string;
  readonly commit: string;
  readonly version: string | null;
  readonly startedAtUtc: string;
  readonly endedAtUtc: string | null;
  readonly outcome: string;
  readonly steps: readonly RunDeployStep[];
  readonly cards: readonly string[] | null;
  readonly cardsDetail: string | null;
  readonly note: string | null;
  readonly outageSeconds: number | null;
  /** The hosts followed a version that was live already. The server did not switch. */
  readonly hostsOnly: boolean;
  readonly lastReportAtUtc: string | null;
}

const RUNNING = 'running';
const SILENT = new Set(['stalled', 'unknown-outcome']);
const PHASE_NAMES = ['Chosen', 'Built', 'Full check', 'Tried on a copy', 'Quiet moment', 'Switch', 'Watched', 'Hosts follow'] as const;
export type StudioPhase = typeof PHASE_NAMES[number];

/** The step names of the deploy chain, of its run reports and of older records, by page step. */
const PHASE_OF: readonly [RegExp, StudioPhase][] = [
  [/^(after the switch|watch): /, 'Watched'],
  [/^before the switch: |^(switch window|switch_window|idle integration lane|idle_lane)$/, 'Quiet moment'],
  [/^(compose override|override|server switch|server-switch|server_switch|switch)$|^switch:/, 'Switch'],
  [/^(builds?|review image|review_image|server-only scope|scope)$|^build:/, 'Built'],
  [/^(full verification|verification)$/, 'Full check'],
  [/^(preflight on production data|preflight|runtime compatibility catalog before the switch|catalog_before)$/, 'Tried on a copy'],
  [/^(agent host install|install|host installed|catalog after the host install|catalog_after_install|review host rollout|review_rollout|review hosts|catalog after the rollout|catalog_final)$|^(host|review-host|coding_install|review_recreate):/, 'Hosts follow'],
];

function phaseOf(step: RunDeployStep): StudioPhase | null {
  const name = step.name.trim().toLowerCase();
  return PHASE_OF.find(([pattern]) => pattern.test(name))?.[1] ?? null;
}

const time = (iso: string | null | undefined) => iso ? Date.parse(iso) : NaN;

function secondsBetween(from: number, to: number): number | null {
  return Number.isFinite(from) && Number.isFinite(to) && to >= from ? Math.round((to - from) / 1000) : null;
}

/** Tries of this installation, newest first. The run report adds the try that has no closed record yet. */
export function studioAttempts(records: readonly RunDeployRecord[], instance: StudioInstance | null): StudioAttempt[] {
  const attempts = records.filter(record => !record.project && !record.environmentId).map((record): StudioAttempt => ({
    id: record.id, commit: record.toCommit, version: record.version, startedAtUtc: record.startedAtUtc,
    endedAtUtc: record.endedAtUtc ?? null, outcome: record.outcome ?? RUNNING, steps: record.steps ?? [],
    cards: record.cardsInRange ?? null, cardsDetail: record.cardRangeDetail ?? null, note: record.note,
    outageSeconds: record.outageSeconds ?? null, lastReportAtUtc: null,
    hostsOnly: !!record.fromCommit && record.fromCommit.toLowerCase() === record.toCommit.toLowerCase(),
  }));
  const run = instance?.latestRun;
  const known = run && attempts.find(attempt => attempt.id === run.id);
  if (run && !run.fromVersionRoute && !known?.endedAtUtc) {
    const steps = run.steps.map((step): RunDeployStep => ({
      name: step.name, startedAtUtc: step.startedAtUtc, endedAtUtc: step.finishedAtUtc, outcome: step.state, note: step.message,
    }));
    const live = instance?.live?.commitSha.toLowerCase() === run.targetCommit.toLowerCase();
    const report: StudioAttempt = {
      id: run.id, commit: run.targetCommit, version: run.version, startedAtUtc: run.startedAtUtc,
      endedAtUtc: run.finishedAtUtc, outcome: run.state, steps, cards: known?.cards ?? cardsOfRun(instance!, run.targetCommit),
      cardsDetail: known?.cardsDetail ?? null, note: run.message, outageSeconds: null, lastReportAtUtc: run.lastReportAtUtc,
      hostsOnly: live && !steps.some(step => ['Full check', 'Quiet moment', 'Switch'].includes(phaseOf(step) ?? '')),
    };
    if (known) attempts.splice(attempts.indexOf(known), 1);
    attempts.push(report);
  }
  return attempts.sort((a, b) => time(b.startedAtUtc) - time(a.startedAtUtc));
}

/** The cards a reported run brings; null when the reports do not say where its commit ends. */
function cardsOfRun({ live, notLiveYet, developCommit }: StudioInstance, commit: string): readonly string[] | null {
  if (live?.commitSha === commit) return live.cards.map(card => card.key);
  const last = developCommit === commit ? notLiveYet.length : notLiveYet.map(card => card.landedCommit).lastIndexOf(commit) + 1;
  return last ? notLiveYet.slice(0, last).map(card => card.key) : null;
}

export type StudioPageState =
  | 'nothing' | 'running' | 'silent' | 'ready' | 'waits' | 'hold' | 'refused' | 'owner' | 'went-back' | 'no-check-result' | 'stopped';

export interface StudioSubject {
  readonly state: StudioPageState;
  /** The version the page describes; null when nothing is prepared. */
  readonly commit: string | null;
  readonly version: string | null;
  readonly attempt: StudioAttempt | null;
  /** The stored next version, when it is the one the page describes. */
  readonly next: NextStudioVersion | null;
}

/** Which version the page describes, and its state. The stored decision is shown as it is. */
export function studioSubject(snapshot: StudioVersionSnapshot, attempts: readonly StudioAttempt[]): StudioSubject {
  const next = snapshot.next;
  const newest = attempts.find(attempt => !attempt.hostsOnly) ?? null;
  const same = !!next && !!newest && next.commit.toLowerCase() === newest.commit.toLowerCase();
  const of = (attempt: StudioAttempt, state: StudioPageState): StudioSubject =>
    ({ state, commit: attempt.commit, version: attempt.version, attempt, next: same ? next : null });

  if (newest?.outcome === RUNNING) return of(newest, 'running');
  // A later question about the same commit is a new try.
  const askedAgain = same && time(next.askedAtUtc) > time(newest.endedAtUtc ?? newest.lastReportAtUtc ?? newest.startedAtUtc);
  if (newest && (!next || same && !askedAgain)) {
    if (newest.outcome === 'rolled-back') return of(newest, 'went-back');
    if (SILENT.has(newest.outcome)) return of(newest, 'silent');
  }
  if (next) {
    return { state: decisionState(snapshot), commit: next.commit, version: next.version, attempt: null, next };
  }
  if (newest && newest.outcome !== 'succeeded') {
    return of(newest, checkHasNoResult(newest) ? 'no-check-result' : 'stopped');
  }
  return { state: 'nothing', commit: null, version: null, attempt: null, next: null };
}

function decisionState({ decision }: StudioVersionSnapshot): StudioPageState {
  switch (decision?.result) {
    case 'needs-owner': return 'owner';
    case 'may-start': return 'ready';
    default: return decision?.reason === 'hold' ? 'hold' : decision?.reason === 'refused' ? 'refused' : 'waits';
  }
}

function failedStep(attempt: StudioAttempt): RunDeployStep | null {
  return attempt.steps.find(step => step.outcome === 'failed' && !step.name.startsWith('After the way back')) ?? null;
}

function checkHasNoResult(attempt: StudioAttempt): boolean {
  const failed = failedStep(attempt);
  return !!failed && phaseOf(failed) === 'Full check' && /has no result|no-result/i.test(failed.note ?? '');
}

/** The page step on which a try ended, or null when no step reports a failure. */
export function failedPhase(attempt: StudioAttempt): StudioPhase | null {
  if (attempt.outcome === 'rolled-back' && attempt.steps.some(step => phaseOf(step) === 'Watched')) return 'Watched';
  const failed = failedStep(attempt);
  return failed && phaseOf(failed);
}

/** The first sentences of the note that say why the server went back. */
export function wayBackReason(attempt: StudioAttempt): string | null {
  const line = [attempt.note, ...attempt.steps.map(step => step.note)].flatMap(note => note?.split('\n') ?? [])
    .find(text => text.includes('The server went back.'));
  const reason = line?.split('The server went back.')[1].split(/\s*(?:Cause outside of the version|The check passes on the old version)/)[0].trim();
  return reason || null;
}

/** The server runs the version of this try, or ran it until it went back. */
export function serverSwitched(attempt: StudioAttempt): boolean {
  return phases(attempt, NaN).get('Switch')?.state === 'succeeded';
}

export interface StudioStep {
  readonly name: StudioPhase;
  readonly tone: StatusTone;
  readonly label: string;
  /** The time a version was chosen. Every other step has a duration. */
  readonly atUtc: string | null;
  readonly seconds: number | null;
  /** Median duration of this step in the records, for a step that has not ended. */
  readonly usualSeconds: number | null;
  readonly current: boolean;
  /** What the deploy service reports about a running or failed step. */
  readonly note: string | null;
}

interface Phase { readonly state: string | null; readonly seconds: number | null; readonly note: string | null }

const NOTHING_REPORTED: Phase = { state: null, seconds: null, note: null };

function phases(attempt: StudioAttempt, nowMs: number): Map<StudioPhase, Phase> {
  const checks = attempt.steps.filter(step => phaseOf(step) === 'Watched');
  const switched = attempt.steps.find(step => /^(server switch|switch)$/i.test(step.name));
  const watchBegan = Math.min(...checks.map(step => time(step.startedAtUtc)).filter(Number.isFinite));
  const result = new Map<StudioPhase, Phase>();
  for (const name of PHASE_NAMES) {
    // The chain names a check "Before the switch: ..." inside the time of its step.
    const steps = attempt.steps.filter(step => phaseOf(step) === name);
    if (!steps.length) continue;
    const spans = steps.filter(step => !step.name.startsWith('Before the switch: ')).map(step => {
      const cut = step === switched && checks.length ? watchBegan : NaN;
      const end = Number.isFinite(cut) ? cut : step.outcome === RUNNING ? nowMs : time(step.endedAtUtc);
      return secondsBetween(time(step.startedAtUtc), end);
    });
    const failed = steps.find(step => step.outcome === 'failed' && !(step === switched && checks.length));
    const running = steps.find(step => step.outcome === RUNNING);
    result.set(name, {
      state: failed ? 'failed' : running ? RUNNING : steps.every(step => step.outcome === 'skipped') ? 'skipped' : 'succeeded',
      seconds: spans.length && spans.every(span => span !== null) ? spans.reduce((sum, span) => sum + span!, 0) : null,
      note: (failed ?? running)?.note ?? null,
    });
  }
  if (checks.length) {
    const ended = Math.max(...[...checks.map(step => time(step.endedAtUtc)), time(switched?.endedAtUtc)].filter(Number.isFinite));
    const failed = attempt.outcome === 'rolled-back';
    result.set('Watched', {
      state: failed ? 'failed' : 'succeeded', seconds: secondsBetween(watchBegan, ended),
      note: failed ? watchNote(checks) : null,
    });
  } else if (switched?.outcome === RUNNING && /^(The new version runs|All checks passed|Round \d)/.test(switched.note ?? '')) {
    // The chain watches inside its switch step; its report says so, but not since when.
    result.set('Switch', { state: 'succeeded', seconds: null, note: null });
    result.set('Watched', { state: RUNNING, seconds: null, note: switched.note ?? null });
  }
  return result;
}

function watchNote(checks: readonly RunDeployStep[]): string | null {
  const failed = checks.find(step => step.outcome === 'failed');
  return failed ? [failed.name.replace(/^[^:]*: /, ''), failed.note].filter(Boolean).join(': ') : null;
}

const LABELS: Record<string, readonly [StatusTone, string]> = {
  succeeded: ['success', 'Done'], failed: ['danger', 'Failed'], running: ['running', 'Running'], skipped: ['neutral', 'Left out'],
};

/** The eight steps of the version on the page. */
export function studioSteps(subject: StudioSubject, attempts: readonly StudioAttempt[], nowMs: number): StudioStep[] {
  const { attempt, next } = subject;
  if (!subject.commit) return [];
  const reported = attempt ? phases(attempt, nowMs) : new Map<StudioPhase, Phase>();
  const hosts = attempts.find(entry => entry.hostsOnly && entry.commit === subject.commit && (!attempt || time(entry.startedAtUtc) >= time(attempt.startedAtUtc)));
  if (hosts && !reported.has('Hosts follow')) reported.set('Hosts follow', phases(hosts, nowMs).get('Hosts follow') ?? NOTHING_REPORTED);

  // Only a finished preparation is offered to Studio: built, checked in full and tried on a copy.
  const comparedAgain = !!attempt && !reported.has('Full check') && reported.has('Quiet moment');
  if (next || comparedAgain) {
    const prepared: Phase = { state: 'succeeded', seconds: null, note: null };
    // The switch of a prepared version compares its builds again. That is not the time of the build.
    if (reported.get('Built')?.state !== 'failed' && !reported.has('Full check')) reported.set('Built', prepared);
    for (const name of ['Full check', 'Tried on a copy'] as const) if (!reported.has(name)) reported.set(name, prepared);
  }
  reported.set('Chosen', { state: 'succeeded', seconds: null, note: null });

  const last = Math.max(...PHASE_NAMES.map((name, index) => reported.get(name)?.state ? index : 0));
  const active = PHASE_NAMES.some(name => reported.get(name)?.state === RUNNING);
  const open = !attempt || attempt.outcome === RUNNING;
  return PHASE_NAMES.map((name, index): StudioStep => {
    const phase = reported.get(name) ?? NOTHING_REPORTED;
    let [tone, label] = LABELS[phase.state ?? ''] ?? unreported(name, index, last, subject);
    if (phase.state === RUNNING && subject.state === 'silent') [tone, label] = ['warning', 'No report'];
    if (open && !phase.state && index === last + 1) label = active || subject.state === 'running' ? 'Next' : 'Waiting';
    return {
      name, tone, label, note: phase.note, seconds: phase.seconds,
      atUtc: name === 'Chosen' ? preparedAt(next) ?? attempt?.startedAtUtc ?? null : null,
      usualSeconds: open && phase.state !== 'succeeded' ? usualSeconds(name, attempts) : null,
      current: phase.state === RUNNING || phase.state === 'failed',
    };
  });
}

function unreported(name: StudioPhase, index: number, last: number, { attempt, state }: StudioSubject): [StatusTone, string] {
  if (!attempt || state === 'running') return ['neutral', index < last ? 'Not reported' : 'Open'];
  if (name === 'Hosts follow' && state === 'went-back') return ['neutral', 'Unchanged'];
  return ['neutral', index < last ? 'Not reported' : 'Not started'];
}

function usualSeconds(name: StudioPhase, attempts: readonly StudioAttempt[]): number | null {
  const known = attempts.filter(attempt => attempt.outcome === 'succeeded')
    .map(attempt => phases(attempt, NaN))
    // The build step of a prepared version only compares.
    .filter(found => name !== 'Built' || found.has('Full check'))
    .map(found => found.get(name)).filter(phase => phase?.state === 'succeeded')
    .map(phase => phase!.seconds);
  return median(known);
}

/** The preparation carries its start in its name: `prepare-20261228T123100Z-<sha>-<id>`. */
function preparedAt(next: NextStudioVersion | null): string | null {
  const parts = /^prepare-(\d{4})(\d\d)(\d\d)T(\d\d)(\d\d)(\d\d)Z-/.exec(next?.attempt ?? '');
  if (!parts) return null;
  const iso = `${parts[1]}-${parts[2]}-${parts[3]}T${parts[4]}:${parts[5]}:${parts[6]}Z`;
  return Number.isFinite(Date.parse(iso)) ? iso : null;
}

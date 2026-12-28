import { moment } from './moment';

/** The four steps of a card in their order. Running work has the first three. */
export const CARD_STEPS = ['coding', 'review', 'merge', 'finished'] as const;
export type CardStepId = (typeof CARD_STEPS)[number];

export const STEP_NAMES: Readonly<Record<CardStepId, string>> = { coding: 'Coding', review: 'Review', merge: 'Merge', finished: 'Finished' };

/** One recorded step; a time nobody recorded is null. */
export interface CardStep {
  readonly step: CardStepId;
  readonly startedAt: string | null;
  readonly endedAt: string | null;
}

export interface CardStepView {
  readonly name: string;
  readonly text: string;
}

export interface CardProgress {
  readonly steps: readonly CardStep[];
  /** Somebody works on the open step now. */
  readonly running: boolean;
  /** No further step follows. */
  readonly over: boolean;
}

function on(text: string): string {
  return text.includes(',') ? `on ${text}` : `at ${text}`;
}

function stepText(step: CardStep, running: boolean, now: Date, timeZone: string): string {
  const start = step.startedAt ? moment(step.startedAt, now, timeZone) : null;
  if (!step.endedAt) {
    if (running) return start ? `Runs since ${start}` : 'Runs now';
    return start ? `Started ${on(start)}` : 'Not measured';
  }
  const end = moment(step.endedAt, now, timeZone);
  return start ? `${start} to ${sameDayEnd(start, end)}` : `Done ${on(end)}`;
}

/** "Saturday, 08:10 to 09:25": the day is said once. */
function sameDayEnd(start: string, end: string): string {
  const [day, time] = end.split(', ');
  return time && start.startsWith(`${day}, `) ? time : end;
}

/** How many of the four steps began; the strip above the list shows them. */
export function stepsBegun(steps: readonly CardStep[]): number {
  return Math.max(-1, ...steps.map(step => CARD_STEPS.indexOf(step.step))) + 1;
}

/** The named steps: the past ones with their times, the running one, and the ones that follow. */
export function stepViews(names: readonly CardStepId[], progress: CardProgress, now: Date, timeZone: string): CardStepView[] {
  const begun = stepsBegun(progress.steps);
  return names.map(id => {
    const step = progress.steps.find(candidate => candidate.step === id);
    if (step) return { name: STEP_NAMES[id], text: stepText(step, progress.running, now, timeZone) };
    // Work went on after this step, so only its record is missing.
    return { name: STEP_NAMES[id], text: progress.over || CARD_STEPS.indexOf(id) < begun ? 'Not measured' : 'Comes next' };
  });
}

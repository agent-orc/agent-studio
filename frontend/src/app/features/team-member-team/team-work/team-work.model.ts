import { dateText, momentText, readTeamBrief, type TeamBrief, type TeamGoal, type TeamResult } from '../../../domain/team/team-brief';

/** What `?view=work` adds to the brief of a team (docs/operations/operator-api.md). */
export interface WorkStep { readonly title: string; readonly due: string; readonly state: string }
interface WorkPerson { readonly name: string }
/** A lead who is a member of the team has its id. */
interface WorkLead extends WorkPerson { readonly member?: string }

export interface WorkGoal extends TeamGoal {
  readonly lead?: WorkLead;
  readonly contributors?: readonly WorkPerson[];
  readonly due?: string;
  readonly stepList?: readonly WorkStep[];
  readonly lastReport?: { readonly at: string; readonly by: string; readonly text: string };
}

export type WorkOutcome = 'waits-for-you' | 'accepted' | 'rejected' | 'nothing-to-do' | 'failed';

export interface WorkResult extends TeamResult {
  readonly result: WorkOutcome;
  readonly reason?: string;
  readonly nextTryAt?: string;
}

export interface WorkSession {
  /** Id of the member. */
  readonly member: string;
  readonly at: string;
  readonly running: boolean;
  readonly kind: 'goal-check' | 'weekly-look' | 'regular-look' | 'second-try' | 'asked';
  readonly target?: string;
}

export interface TeamWork extends TeamBrief {
  readonly goals: readonly WorkGoal[];
  readonly activity: readonly WorkResult[];
  /** Sessions that finished since midnight in the workspace time zone. */
  readonly today: number;
  readonly proposalsOpen: number;
  readonly week: { readonly used: number; readonly limit: number };
  readonly next: readonly WorkSession[];
}

/** The answer of the server, or null when it is not the work of a team. */
export function readTeamWork(value: unknown): TeamWork | null {
  const work = readTeamBrief(value) as Partial<TeamWork> | null;
  return work && Array.isArray(work.next) && work.week ? work as TeamWork : null;
}

/** "Quinn", "Quinn and Mara", "Quinn, Mara and Sam". */
export function nameList(names: readonly string[]): string {
  return names.length < 2 ? names.join('') : `${names.slice(0, -1).join(', ')} and ${names.at(-1)}`;
}

/** "10 January"; the year stands only where the day alone would be unclear. */
export function dayText(date: string, now: Date): string {
  const near = Math.abs(new Date(`${date}T00:00`).getTime() - now.getTime()) < 183 * 86_400_000;
  return near ? new Date(`${date}T00:00`).toLocaleDateString('en-GB', { day: 'numeric', month: 'long' }) : dateText(date, now);
}

export function clockText(at: Date): string {
  return at.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
}

/** "today 07:00" at the start of a line or sentence. */
export function momentStart(iso: string, now: Date): string {
  const text = momentText(iso, now);
  return text.charAt(0).toUpperCase() + text.slice(1);
}

/** The next try of a session; a planned time that has passed waits for a free place. */
export function nextTryText(iso: string, now: Date): string {
  return new Date(iso) <= now ? 'Next try as soon as there is a free place.' : `Next try ${momentText(iso, now)}.`;
}

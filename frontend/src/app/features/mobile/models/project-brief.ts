import { BRIEF_STAGES, type BriefStageId } from './brief-stage';
import { joinWords, numberWord } from './words';

/** `none` means that nobody measures it; it is never a warning. */
export type BriefState = 'ok' | 'warning' | 'none';

export interface BriefNumber {
  readonly id: string;
  readonly name: string;
  readonly value: number | null;
  readonly unit: string;
  readonly target?: number;
  readonly better: 'higher' | 'lower';
  readonly state: BriefState;
  readonly means?: string;
  readonly how?: string;
  /** Weekly values, oldest first; null is a week without a value. */
  readonly series?: readonly (number | null)[];
}

export interface BriefStage {
  readonly id: BriefStageId;
  readonly state: BriefState;
  readonly numbers: readonly BriefNumber[];
}

/** The number that measures the success of a project. */
interface BriefSuccess {
  readonly stage: BriefStageId;
  readonly id: string;
  readonly name: string;
  readonly value: number | null;
  readonly unit: string;
  readonly better: 'higher' | 'lower';
  readonly target: number;
  readonly verdict: 'yes' | 'no' | 'not-measured';
}

export interface BriefProject {
  readonly id: string;
  readonly name: string;
  readonly workspace: string;
  readonly success: BriefSuccess | null;
  readonly stages: readonly BriefStage[];
  /** Stages whose data the server could not read. */
  readonly unread?: readonly string[];
  /** The person may choose the measure of success. */
  readonly canSetMeasure?: boolean;
}

interface BriefTotal {
  readonly stage: string;
  readonly name?: string;
  readonly value: number | null;
  readonly unit?: string;
}

/** `GET /api/operator/projects/brief`. */
export interface ProjectsBrief {
  readonly measuredAt: string | null;
  readonly workspaces: readonly { readonly id: string; readonly name: string }[];
  readonly totals: readonly BriefTotal[];
  readonly projects: readonly BriefProject[];
  /** The last kind of detail the server left out to keep the answer small. */
  readonly shortened?: string;
}

/** The answer of the server, or null when it is not a brief. */
export function readProjectsBrief(value: unknown): ProjectsBrief | null {
  const brief = value as Partial<ProjectsBrief> | null;
  return Array.isArray(brief?.projects) && Array.isArray(brief.workspaces) && Array.isArray(brief.totals) ? brief as ProjectsBrief : null;
}

const STAGE_TEXTS: Readonly<Record<BriefStageId, { readonly name: string; readonly question: string }>> = {
  build: { name: 'Build', question: 'Does the work get done?' },
  release: { name: 'Release', question: 'Do new versions go out?' },
  run: { name: 'Run', question: 'Does it run?' },
  use: { name: 'Use', question: 'Do people use it?' },
  learn: { name: 'Learn', question: 'What do people tell us?' },
};
export const stageName = (stage: BriefStageId): string => STAGE_TEXTS[stage].name;
export const stageQuestion = (stage: BriefStageId): string => STAGE_TEXTS[stage].question;

/** After Learn comes Build again. */
export function nextStage(stage: BriefStageId): BriefStageId {
  return BRIEF_STAGES[(BRIEF_STAGES.indexOf(stage) + 1) % BRIEF_STAGES.length];
}

export function stateWord(state: BriefState): string {
  return state === 'ok' ? 'Fine' : state === 'warning' ? 'Needs a look' : 'Not measured';
}

export function stageOf(project: BriefProject, id: BriefStageId): BriefStage {
  return project.stages.find(stage => stage.id === id) ?? { id, state: 'none', numbers: [] };
}

/** What the sign of a project shows: the state of each stage outside, the measure of success inside. */
export interface ProjectLoop {
  readonly stages: readonly BriefState[];
  readonly verdict: BriefSuccess['verdict'] | 'no-measure';
}

export function loopOf(project: BriefProject): ProjectLoop {
  return { stages: BRIEF_STAGES.map(id => stageOf(project, id).state), verdict: project.success?.verdict ?? 'no-measure' };
}

const VERDICT_WORDS: Readonly<Record<ProjectLoop['verdict'], string>> = {
  'yes': 'Successful', 'no': 'Misses its target', 'not-measured': 'The measure of success is not measured', 'no-measure': 'No measure for success',
};

/** The whole sign as one text: "Misses its target. Build: fine, Release: needs a look, …" */
export function loopText(loop: ProjectLoop): string {
  return `${VERDICT_WORDS[loop.verdict]}. ${BRIEF_STAGES.map((id, index) => `${stageName(id)}: ${stateWord(loop.stages[index]).toLowerCase()}`).join(', ')}`;
}

/** The state of the sign inside: nobody knows without a value or without a measure. */
export function verdictState(verdict: ProjectLoop['verdict']): BriefState {
  return verdict === 'yes' ? 'ok' : verdict === 'no' ? 'warning' : 'none';
}

/** "Look at Run and Learn"; null when no stage needs it. */
export function lookText(project: BriefProject): string | null {
  const open = BRIEF_STAGES.filter(id => stageOf(project, id).state === 'warning').map(stageName);
  return open.length > 0 ? `Look at ${joinWords(open)}` : null;
}

export function missesTarget(project: BriefProject): boolean {
  return project.success?.verdict === 'no';
}

/** The sentence below the title: how many projects do well, and which ones do not. */
export function projectsLead(projects: readonly BriefProject[]): string | null {
  if (projects.length === 0) return null;
  const look = projects.filter(project => missesTarget(project) || lookText(project) !== null);
  // Without one measured stage nobody knows whether the project does well.
  const unknown = projects.filter(project => !look.includes(project) && loopOf(project).stages.every(state => state === 'none'));
  const well = projects.length - look.length - unknown.length;
  if (unknown.length === projects.length) return 'Nothing is measured yet.';
  const names = (list: readonly BriefProject[], one: string, many: string) => list.length > 2 ? `${numberWord(list.length)} ${many}.`
    : `${joinWords(list.map(project => project.name))} ${list.length === 1 ? one : many.replace(/^projects /, '')}.`;
  const parts: string[] = [];
  if (well === projects.length) parts.push(well === 1 ? 'The project does well.' : `All ${numberWord(well).toLowerCase()} do well.`);
  else if (well > 0) parts.push(`${numberWord(well)} of ${numberWord(projects.length).toLowerCase()} ${well === 1 ? 'does' : 'do'} well.`);
  if (look.length > 0) parts.push(names(look, 'needs a look', 'projects need a look'));
  if (unknown.length > 0) parts.push(names(unknown, 'is not measured yet', 'projects are not measured yet'));
  return parts.join(' ');
}

const rounded = (value: number, digits: number): string => value.toLocaleString('en-GB', { maximumFractionDigits: digits });
/** Units that need a word beside the number, with the one a person reads and types. */
const UNITS: Readonly<Record<string, { readonly one: string; readonly many: string; readonly factor: number }>> = {
  hours: { one: ' hour', many: ' hours', factor: 1 },
  minutes: { one: ' minute', many: ' minutes', factor: 1 },
  days: { one: ' day', many: ' days', factor: 1 },
  percent: { one: ' %', many: ' %', factor: 1 },
  ms: { one: ' s', many: ' s', factor: 1000 },
};

/** "71 %", "5 hours", "0.12 s" or "41"; the name of a number says what it counts. */
export function valueText(value: number | null, unit: string): string {
  if (value === null) return 'Not measured';
  const shown = UNITS[unit];
  if (!shown) return rounded(value, 1);
  const converted = value / shown.factor;
  return rounded(converted, 2) + (converted === 1 ? shown.one : shown.many);
}

/** The unit a person types a target in: "seconds" for a number the server gives in milliseconds. */
export function inputUnit(unit: string): string {
  return unit === 'ms' ? 'seconds' : unit;
}

/** The typed target in the unit of the server, or null when the number cannot have it. */
export function parseTarget(text: string, unit: string): number | null {
  const plain = text.trim().replace(',', '.');
  if (!/^\d+(\.\d+)?$/.test(plain)) return null;
  const target = Number(plain) * (UNITS[unit]?.factor ?? 1);
  return !Number.isFinite(target) || (unit === 'percent' && target > 100) ? null : Math.round(target * 1000) / 1000;
}

/** "at least 300" or "at most 2.5 s" */
export function targetText(target: number, unit: string, better: BriefNumber['better']): string {
  return `${better === 'higher' ? 'at least' : 'at most'} ${valueText(target, unit)}`;
}

/** The number that speaks for a stage: one that needs a look, then the measure of success, then the first with a value. */
export function leadNumber(project: BriefProject, id: BriefStageId): BriefNumber | null {
  const { numbers } = stageOf(project, id);
  return numbers.find(number => number.state === 'warning') ?? numbers.find(number => number.id === project.success?.id)
    ?? numbers.find(number => number.value !== null) ?? null;
}

/** The measure of success with everything the brief knows about it; its stage has no numbers while nobody measures it. */
export function successNumber(project: BriefProject): BriefNumber | null {
  const { success } = project;
  if (!success) return null;
  return stageOf(project, success.stage).numbers.find(number => number.id === success.id)
    ?? { ...success, state: verdictState(success.verdict) };
}

/** The numbers a person can choose as the measure of success. */
export function measurable(project: BriefProject): readonly BriefNumber[] {
  return project.stages.flatMap(stage => stage.numbers).filter(number => number.value !== null);
}

/** How the number moved in the last weeks: "It has fallen for three weeks." Null without two values in a row. */
export function trendText(series: readonly (number | null)[] | undefined): string | null {
  const step = (index: number): number | null => {
    const [before, now] = [series?.[index - 1] ?? null, series?.[index] ?? null];
    return before === null || now === null ? null : Math.sign(now - before);
  };
  const last = (series?.length ?? 0) - 1;
  const direction = step(last);
  if (direction === null) return null;
  if (direction === 0) return 'It is the same as the week before.';
  let weeks = 1;
  while (step(last - weeks) === direction) weeks++;
  return weeks === 1 ? `It is ${direction > 0 ? 'higher' : 'lower'} than the week before.`
    : `It has ${direction > 0 ? 'risen' : 'fallen'} for ${numberWord(weeks).toLowerCase()} weeks.`;
}

/** The last day of every week, "27 Dec" for the newest one. */
export function weekLabels(measuredAt: string | null, weeks: number): readonly string[] {
  const end = measuredAt === null ? NaN : Date.parse(measuredAt);
  return Array.from({ length: weeks }, (_, index) => Number.isNaN(end) ? ''
    : new Date(end - 7 * 86_400_000 * (weeks - 1 - index)).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', timeZone: 'UTC' }));
}

/** What a stage without a shown number says. Null when it has numbers. */
export function emptyStageText(project: BriefProject, id: BriefStageId): string | null {
  const stage = stageOf(project, id);
  if (stage.numbers.length > 0) return null;
  if (stage.state !== 'none') return 'The numbers of this stage are left out here, because there are many projects.';
  return project.unread?.includes(id) ? 'The server could not read these numbers yet. It tries again every five minutes.'
    : 'Nobody measures this stage yet.';
}

/** What the server left out because there are many projects; null when the answer is complete. */
export function shortenedText(brief: ProjectsBrief): string | null {
  switch (brief.shortened) {
    case undefined: return null;
    case 'series': return 'There are many projects, so the lines are left out.';
    case 'numbers': return 'There are many projects, so only the most important numbers are shown.';
    default: return 'There are many projects, so the lines and explanations are left out.';
  }
}

interface TotalText {
  /** The value, or null when nobody measures the stage. */
  readonly value: string | null;
  /** One word for the narrow cell. */
  readonly short: string;
  /** What the value counts. */
  readonly long: string;
}

const TOTAL_WORDS: Partial<Record<BriefStageId, { readonly short: string; readonly long: string }>> = {
  build: { short: 'cards', long: 'cards finished in 7 days' },
  release: { short: 'versions', long: 'versions in 7 days' },
  run: { short: 'answered', long: 'of requests answered' },
};

export function totalText(brief: ProjectsBrief, stage: BriefStageId): TotalText {
  const total = brief.totals.find(entry => entry.stage === stage);
  if (!total || total.value === null) return { value: null, short: 'not measured', long: stageName(stage) };
  const words = TOTAL_WORDS[stage] ?? { short: total.unit ?? '', long: total.name ?? '' };
  // One digit fits the cell; rounding down keeps 99.96 from reading as a full score.
  const value = total.unit === 'percent' ? Math.floor(total.value * 10) / 10 : total.value;
  return { value: valueText(value, total.unit ?? ''), ...words };
}

const URGENCY: Readonly<Record<BriefState, number>> = { warning: 0, ok: 1, none: 2 };

/** The projects of one stage, those that need a look first. */
export function byUrgency(projects: readonly BriefProject[], stage: BriefStageId): readonly BriefProject[] {
  return [...projects].sort((a, b) => URGENCY[stageOf(a, stage).state] - URGENCY[stageOf(b, stage).state]);
}

/** The projects in the order of the workspaces; a workspace the answer does not name comes last. */
export function byWorkspace(brief: ProjectsBrief): readonly { readonly id: string; readonly name: string; readonly projects: readonly BriefProject[] }[] {
  const known = new Set(brief.workspaces.map(workspace => workspace.id));
  const groups = brief.workspaces.map(workspace => ({ ...workspace, projects: brief.projects.filter(project => project.workspace === workspace.id) }));
  const others = brief.projects.filter(project => !known.has(project.workspace));
  return [...groups, { id: '', name: 'Other projects', projects: others }].filter(group => group.projects.length > 0);
}

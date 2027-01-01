import type { BoardCardReference, GroupedJobs, GroupedJobsResponse, TaskInfo } from './task.model';
import { TaskState, boardCardReferenceKey } from './task.model';
import { laneName } from './lane-presentation';

/**
 * Increment 3 Work area (AGT-5020): the open lanes in the three groups Plan,
 * Run and Decide. Overview, Projects and the Taskboard header all count from
 * this one table, so every total is the sum of the lanes it names (R3).
 *
 * Completed and Archive are not open work; they stay out of every open total.
 * `3b-code-not-complete` is the board's hide-when-empty Run park lane; it is
 * counted, and shown, only while it holds cards.
 */
export type WorkGroupId = 'plan' | 'run' | 'decide';

interface WorkLaneDef {
  readonly state: string;
  readonly group: WorkGroupId;
  readonly field: keyof GroupedJobs;
  readonly hideWhenEmpty?: true;
}

const WORK_LANES: readonly WorkLaneDef[] = [
  { state: TaskState.Backlog, group: 'plan', field: 'backlog' },
  { state: TaskState.Preparation, group: 'plan', field: 'preparation' },
  { state: TaskState.Ready, group: 'plan', field: 'ready' },
  { state: TaskState.Progress, group: 'run', field: 'progress' },
  { state: TaskState.CodeNotComplete, group: 'run', field: 'codeNotComplete', hideWhenEmpty: true },
  { state: TaskState.AutoReview, group: 'run', field: 'autoReview' },
  { state: TaskState.Escalated, group: 'decide', field: 'escalated' },
  { state: TaskState.HumanReview, group: 'decide', field: 'humanReview' },
];

export const WORK_GROUPS: readonly { readonly id: WorkGroupId; readonly label: string }[] = [
  { id: 'plan', label: 'Plan' },
  { id: 'run', label: 'Run' },
  { id: 'decide', label: 'Decide' },
];

interface WorkLaneCount {
  readonly state: string;
  readonly name: string;
  readonly group: WorkGroupId;
  readonly count: number;
}

interface WorkGroupCount {
  readonly id: WorkGroupId;
  readonly label: string;
  readonly lanes: readonly WorkLaneCount[];
  /** Sum of `lanes` (R3). */
  readonly total: number;
}

export interface WorkLaneSummary {
  readonly lanes: readonly WorkLaneCount[];
  readonly groups: readonly WorkGroupCount[];
  /** Sum of the group totals, which is also the sum of `lanes` (R3). */
  readonly total: number;
}

type ProjectFilter = (task: TaskInfo) => boolean;

function laneTasks(grouped: GroupedJobs, field: keyof GroupedJobs): readonly TaskInfo[] {
  const value = grouped[field];
  return Array.isArray(value) ? value : [];
}

/** Open cards per lane and per group, optionally for one project. */
export function summarizeOpenWork(grouped: GroupedJobs, project: string | null = null): WorkLaneSummary {
  const keep: ProjectFilter = project === null ? () => true : task => task.projectName === project;
  const lanes = WORK_LANES
    .map(def => ({ def, count: laneTasks(grouped, def.field).filter(keep).length }))
    .filter(({ def, count }) => !def.hideWhenEmpty || count > 0)
    .map(({ def, count }): WorkLaneCount => ({ state: def.state, name: laneName(def.state), group: def.group, count }));
  const groups = WORK_GROUPS.map((group): WorkGroupCount => {
    const members = lanes.filter(lane => lane.group === group.id);
    return { id: group.id, label: group.label, lanes: members, total: sum(members.map(lane => lane.count)) };
  });
  return { lanes, groups, total: sum(groups.map(group => group.total)) };
}

/** Every open card of the summary's lanes, for "running now" and oldest-card lookups. */
export function openTasksIn(grouped: GroupedJobs, states: readonly string[]): TaskInfo[] {
  return WORK_LANES.filter(def => states.includes(def.state)).flatMap(def => laneTasks(grouped, def.field));
}

/** The card that has waited longest in its lane, by `enteredLaneAt` (falls back to last activity). */
export function oldestInLane(tasks: readonly TaskInfo[]): TaskInfo | null {
  let oldest: TaskInfo | null = null;
  for (const task of tasks) {
    if (!oldest || laneSince(task) < laneSince(oldest)) oldest = task;
  }
  return oldest;
}

export function laneSince(task: TaskInfo): number {
  const at = Date.parse(task.enteredLaneAt ?? '') || Date.parse(task.lastActivity ?? '');
  return Number.isNaN(at) ? Number.POSITIVE_INFINITY : at;
}

/** "42m", "5h", "3d": how long a card has been in its lane. Empty when unknown. */
export function laneAge(task: Pick<TaskInfo, 'enteredLaneAt' | 'lastActivity'>, nowMs: number): string {
  const at = Date.parse(task.enteredLaneAt ?? '') || Date.parse(task.lastActivity ?? '');
  if (Number.isNaN(at)) return '';
  const minutes = Math.max(0, Math.round((nowMs - at) / 60_000));
  if (minutes < 60) return `${minutes}m`;
  const hours = Math.round(minutes / 60);
  if (hours < 48) return `${hours}h`;
  return `${Math.round(hours / 24)}d`;
}

export interface ProjectWorkRow {
  readonly project: string;
  readonly summary: WorkLaneSummary;
  /** Cards that entered Completed within the recent window. */
  readonly completedRecent: number;
}

export interface ProjectWorkTable {
  readonly rows: readonly ProjectWorkRow[];
  /** Column sums over `rows` (R3): lanes, groups, open total and completed. */
  readonly totals: {
    readonly lanes: readonly WorkLaneCount[];
    readonly groups: readonly WorkGroupCount[];
    readonly open: number;
    readonly completedRecent: number;
  };
}

export const RECENT_COMPLETED_DAYS = 5;

/**
 * One row per project with open cards by lane, and a total row that is the
 * column sum of the rows. `projects` names the registry projects to list even
 * without cards; a project that only the board knows still gets its row, so
 * the open total always equals the board's open total. `recentDays` is the
 * window of `completedRecent`.
 */
export function projectWorkTable(
  grouped: GroupedJobs, projects: readonly string[], nowMs: number, recentDays = RECENT_COMPLETED_DAYS,
): ProjectWorkTable {
  const names = [...projects];
  for (const task of allTasks(grouped)) {
    if (task.projectName && !names.includes(task.projectName)) names.push(task.projectName);
  }
  const since = nowMs - recentDays * 86_400_000;
  const rows = names.map((project): ProjectWorkRow => ({
    project,
    summary: summarizeOpenWork(grouped, project),
    completedRecent: laneTasks(grouped, 'completed')
      .filter(task => task.projectName === project && laneSince(task) >= since && laneSince(task) <= nowMs).length,
  }));
  return { rows, totals: columnTotals(rows) };
}

/**
 * The board feed with the cards it holds back. The server sends the newest 20
 * completed cards, and the first 20 of an open lane with more than 100, and
 * lists the rest as `laneReferences`. Those references name the project and the
 * time a card entered its lane, which is all a count reads; use the result for
 * counting only. A card the feed holds in any lane is where the feed says.
 */
export function withUnloadedCards(grouped: GroupedJobs, references: GroupedJobsResponse['laneReferences']): GroupedJobs {
  const lanes = Object.entries(references ?? {}) as [keyof GroupedJobs, BoardCardReference[]][];
  if (!lanes.length) return grouped;
  const loaded = new Set(allTasks(grouped).map(task => `${task.projectName}::${task.key ?? task.id}`));
  const complete = { ...grouped };
  for (const [lane, cards] of lanes) {
    const missing = cards.filter(card => !loaded.has(boardCardReferenceKey(card)))
      .map(({ projectName, key, enteredLaneAt }) => ({ projectName, key, id: key, enteredLaneAt }) as TaskInfo);
    complete[lane] = [...laneTasks(grouped, lane), ...missing];
  }
  return complete;
}

function columnTotals(rows: readonly ProjectWorkRow[]): ProjectWorkTable['totals'] {
  const laneStates = [...new Set(rows.flatMap(row => row.summary.lanes.map(lane => lane.state)))];
  const lanes = WORK_LANES.filter(def => laneStates.includes(def.state)).map((def): WorkLaneCount => ({
    state: def.state, name: laneName(def.state), group: def.group,
    count: sum(rows.map(row => row.summary.lanes.find(lane => lane.state === def.state)?.count ?? 0)),
  }));
  const groups = WORK_GROUPS.map((group): WorkGroupCount => ({
    id: group.id, label: group.label, lanes: lanes.filter(lane => lane.group === group.id),
    total: sum(rows.map(row => row.summary.groups.find(entry => entry.id === group.id)?.total ?? 0)),
  }));
  return {
    lanes, groups,
    open: sum(rows.map(row => row.summary.total)),
    completedRecent: sum(rows.map(row => row.completedRecent)),
  };
}

export interface CompletedDay {
  /** UTC date, `YYYY-MM-DD`. */
  readonly date: string;
  readonly count: number;
}

/** Cards now in Completed per UTC day over the last `days` days, oldest first. Archived cards are not counted. */
export function completedPerDay(grouped: GroupedJobs, nowMs: number, days = 7): CompletedDay[] {
  const dates = Array.from({ length: days }, (_, index) =>
    new Date(nowMs - (days - 1 - index) * 86_400_000).toISOString().slice(0, 10));
  const counts = new Map(dates.map(date => [date, 0]));
  for (const task of laneTasks(grouped, 'completed')) {
    const at = laneSince(task);
    if (!Number.isFinite(at)) continue;
    const date = new Date(at).toISOString().slice(0, 10);
    if (counts.has(date)) counts.set(date, counts.get(date)! + 1);
  }
  return dates.map(date => ({ date, count: counts.get(date)! }));
}

function allTasks(grouped: GroupedJobs): TaskInfo[] {
  return [...WORK_LANES.map(def => def.field), 'completed' as const]
    .flatMap(field => laneTasks(grouped, field));
}

export function sum(values: readonly number[]): number {
  return values.reduce((total, value) => total + value, 0);
}

/** "Plan 3 + Run 2 + Decide 1 = 6": the total is computed from the parts it names (R3). */
export function sumSentence(parts: readonly { readonly label: string; readonly value: number }[]): string {
  return `${parts.map(part => `${part.label} ${part.value}`).join(' + ')} = ${sum(parts.map(part => part.value))}`;
}

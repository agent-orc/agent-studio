import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

/**
 * Wire shapes of the milestone API (AGT-5024, docs/system/contracts/milestones.md)
 * and the pure helpers the Progress & Story view (AGT-5026) renders them with.
 */

type MilestoneState = 'proposed' | 'confirmed' | 'rejected';

interface MilestoneSecondOpinion { by: string; kind: string; verdict: string; }

interface MilestoneDecisionLink {
  key: string;
  choice: string | null;
  decidedBy: string | null;
  decidedByKind: string;
  /** `decision`, `card` or `course-correction`. */
  relation: string;
  cardKey?: string | null;
}

interface MilestoneCourseCorrection {
  id: string;
  text: string;
  author: string;
  at: string;
  /** `open` until the team lead answers it, then `answered`. */
  state: string;
  decisionRecordKey: string;
}

export interface MilestoneModelUsage { model: string; tokens: number; cost: number; }

interface MilestoneUsage {
  cards: number;
  tokens: number;
  cost: number;
  /** False when a call had no catalog price, so `cost` is a lower bound. */
  allPriced: boolean;
  models: MilestoneModelUsage[];
}

export interface MilestoneAreaChange { area: string; filesChanged: number; linesAdded: number; linesRemoved: number; }
interface MilestoneFileChange { path: string; linesAdded: number; linesRemoved: number; }

export interface MilestoneCodeChange {
  /** `compared`, `first-milestone` or `unavailable`. */
  state: string;
  fromMilestoneId: string | null;
  fromCommit: string | null;
  note: string | null;
  areas: MilestoneAreaChange[];
  filesChanged: number;
  linesAdded: number;
  linesRemoved: number;
  testFilesChanged: number;
  testLinesAdded: number;
  testLinesRemoved: number;
  topFiles: MilestoneFileChange[];
}

interface MilestoneScreenshot { cardKey: string; takenAt: string; relativePath: string; url: string; caption: string; }

export interface MilestoneViewChange {
  view: string;
  /** The Studio hash route of the view, or null when no screenshot names one. */
  route: string | null;
  before: MilestoneScreenshot;
  after: MilestoneScreenshot;
}

interface MilestoneUiChange { viewsChanged: number; views: MilestoneViewChange[]; }

export interface Milestone {
  id: string;
  project: string;
  name: string;
  sourceKind: string;
  sourceRef: string;
  commit: string;
  category: string;
  story: string | null;
  proposedBy: string;
  state: MilestoneState;
  decisionRecordKey: string | null;
  createdAt: string;
  decidedAt: string | null;
  decidedBy: string | null;
  decidedByKind: string | null;
  decisionReason: string | null;
  secondOpinion: MilestoneSecondOpinion | null;
  pitch: string | null;
  previousMilestoneId: string | null;
  decisions: MilestoneDecisionLink[];
  seenBy: string[];
  courseCorrections: MilestoneCourseCorrection[];
  codeChange: MilestoneCodeChange;
  uiChange: MilestoneUiChange;
  usage: MilestoneUsage;
}

interface MilestoneOpenCourseCorrection {
  milestoneId: string;
  id: string;
  text: string;
  author: string;
  at: string;
  decisionRecordKey: string;
}

export interface MilestoneSummary {
  unreadCount: number;
  openCourseCorrections: MilestoneOpenCourseCorrection[];
  /** Share of team-member decisions among team-member and owner decisions, 0 to 1; null when none count. */
  autonomyShare: number | null;
  teamMemberDecisions: number;
  ownerDecisions: number;
  codeChangeByArea: MilestoneAreaChange[];
}

export interface MilestoneDay {
  /** `yyyy-MM-dd`, a UTC calendar day. */
  date: string;
  milestoneCount: number;
  linesAdded: number;
  linesRemoved: number;
  viewsChanged: number;
  tokens: number;
  cost: number;
  models: MilestoneModelUsage[];
}

export interface MilestoneList { milestones: Milestone[]; summary: MilestoneSummary; days: MilestoneDay[]; }

/** The digest filters; each maps to the API `filter` (null lists every milestone). */
export type MilestoneFilter = 'all' | 'autonomous' | 'ui' | 'ops' | 'unread';

export const MILESTONE_FILTERS: readonly { value: MilestoneFilter; label: string }[] = [
  { value: 'all', label: 'All' },
  { value: 'autonomous', label: 'Autonomous' },
  { value: 'ui', label: 'UI' },
  { value: 'ops', label: 'Ops' },
  { value: 'unread', label: 'Unread' },
];

export function apiFilter(filter: MilestoneFilter): string | null {
  return filter === 'all' ? null : filter;
}

/**
 * The digests of several projects as one (AGT-5116, Progress & Story with All
 * projects): milestones and course corrections together, counts summed, the
 * autonomy share over all counted decisions, areas, days and models merged by
 * name, so each total equals the sum of the projects' totals.
 */
export function mergeMilestoneLists(lists: readonly MilestoneList[]): MilestoneList {
  const teamMemberDecisions = sum(lists, list => list.summary.teamMemberDecisions);
  const ownerDecisions = sum(lists, list => list.summary.ownerDecisions);
  const counted = teamMemberDecisions + ownerDecisions;
  return {
    milestones: newestFirst(lists.flatMap(list => list.milestones)),
    summary: {
      unreadCount: sum(lists, list => list.summary.unreadCount),
      openCourseCorrections: lists.flatMap(list => list.summary.openCourseCorrections)
        .sort((a, b) => Date.parse(b.at) - Date.parse(a.at)),
      autonomyShare: counted > 0 ? teamMemberDecisions / counted : null,
      teamMemberDecisions,
      ownerDecisions,
      codeChangeByArea: mergeAreas(lists.flatMap(list => list.summary.codeChangeByArea)),
    },
    days: mergeDays(lists.flatMap(list => list.days)),
  };
}

function sum<T>(items: readonly T[], value: (item: T) => number): number {
  return items.reduce((total, item) => total + value(item), 0);
}

function mergeAreas(areas: readonly MilestoneAreaChange[]): MilestoneAreaChange[] {
  const byArea = new Map<string, MilestoneAreaChange>();
  for (const area of areas) {
    const known = byArea.get(area.area);
    byArea.set(area.area, known ? {
      area: area.area,
      filesChanged: known.filesChanged + area.filesChanged,
      linesAdded: known.linesAdded + area.linesAdded,
      linesRemoved: known.linesRemoved + area.linesRemoved,
    } : { ...area });
  }
  return [...byArea.values()].sort((a, b) => (b.linesAdded + b.linesRemoved) - (a.linesAdded + a.linesRemoved) || a.area.localeCompare(b.area));
}

function mergeDays(days: readonly MilestoneDay[]): MilestoneDay[] {
  const byDate = new Map<string, MilestoneDay>();
  for (const day of days) {
    const known = byDate.get(day.date);
    byDate.set(day.date, known ? {
      date: day.date,
      milestoneCount: known.milestoneCount + day.milestoneCount,
      linesAdded: known.linesAdded + day.linesAdded,
      linesRemoved: known.linesRemoved + day.linesRemoved,
      viewsChanged: known.viewsChanged + day.viewsChanged,
      tokens: known.tokens + day.tokens,
      cost: known.cost + day.cost,
      models: mergeModels([...known.models, ...day.models]),
    } : { ...day, models: mergeModels(day.models) });
  }
  return [...byDate.values()].sort((a, b) => b.date.localeCompare(a.date));
}

function mergeModels(models: readonly MilestoneModelUsage[]): MilestoneModelUsage[] {
  const byModel = new Map<string, MilestoneModelUsage>();
  for (const model of models) {
    const known = byModel.get(model.model);
    byModel.set(model.model, known
      ? { model: model.model, tokens: known.tokens + model.tokens, cost: known.cost + model.cost }
      : { ...model });
  }
  return [...byModel.values()];
}

/** One day chapter: the API day rollup and the listed milestones of that UTC day, newest first. */
export interface MilestoneChapter { day: MilestoneDay; milestones: Milestone[]; }

/**
 * Group the listed milestones by the API `days`. A milestone is placed by the
 * UTC date of its `createdAt`, the same key the API rolls the days up by. A
 * milestone whose day the API did not list (never expected) gets no chapter
 * rather than a made-up rollup.
 */
export function chaptersOf(list: MilestoneList): MilestoneChapter[] {
  const byDate = new Map<string, Milestone[]>();
  for (const milestone of newestFirst(list.milestones)) {
    const date = utcDate(milestone.createdAt);
    byDate.set(date, [...(byDate.get(date) ?? []), milestone]);
  }
  return list.days
    .map(day => ({ day, milestones: byDate.get(day.date) ?? [] }))
    .filter(chapter => chapter.milestones.length > 0);
}

/** The API already lists newest first; sorting again keeps the view right for any order. */
export function newestFirst(milestones: readonly Milestone[]): Milestone[] {
  return milestones.slice().sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt) || naturalIdOrder(b.id, a.id));
}

function naturalIdOrder(a: string, b: string): number {
  return a.localeCompare(b, 'en', { numeric: true });
}

function utcDate(iso: string): string {
  const time = Date.parse(iso);
  return Number.isNaN(time) ? '' : new Date(time).toISOString().slice(0, 10);
}

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const WEEKDAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

/** "Today · Sunday, 13 Dec 2026" for a `yyyy-MM-dd` UTC day, measured against `now`. */
export function dayTitle(date: string, now: number): string {
  const [year, month, day] = date.split('-').map(Number);
  if (!year || !month || !day) return date;
  const at = Date.UTC(year, month - 1, day);
  const label = `${WEEKDAYS[new Date(at).getUTCDay()]}, ${day} ${MONTHS[month - 1]} ${year}`;
  const today = utcDate(new Date(now).toISOString());
  const offset = Math.round((Date.parse(today) - at) / 86_400_000);
  if (offset === 0) return `Today · ${label}`;
  if (offset === 1) return `Yesterday · ${label}`;
  return label;
}

/** "13 Dec · 21:20 UTC": the day chapters are UTC days, so the time is UTC as well. */
export function milestoneTime(iso: string): string {
  const time = Date.parse(iso);
  if (Number.isNaN(time)) return '';
  const at = new Date(time);
  const clock = `${String(at.getUTCHours()).padStart(2, '0')}:${String(at.getUTCMinutes()).padStart(2, '0')}`;
  return `${at.getUTCDate()} ${MONTHS[at.getUTCMonth()]} · ${clock} UTC`;
}

export function formatCount(value: number): string {
  return Math.round(value).toLocaleString('en-US');
}

/** "812k tok", "1.2M tok", "640 tok". */
export function formatTokens(tokens: number): string {
  if (tokens >= 1_000_000) return `${trimFixed(tokens / 1_000_000, 1)}M tok`;
  if (tokens >= 1_000) return `${Math.round(tokens / 1_000)}k tok`;
  return `${Math.round(tokens)} tok`;
}

/** "$5.48"; a lower bound when a call had no catalog price. */
export function formatCost(cost: number, allPriced = true): string {
  return `${allPriced ? '' : '≥ '}$${cost.toFixed(2)}`;
}

export function usageLabel(usage: { tokens: number; cost: number; allPriced?: boolean }): string {
  return `${formatTokens(usage.tokens)} · ${formatCost(usage.cost, usage.allPriced ?? true)}`;
}

export function modelsLabel(models: readonly MilestoneModelUsage[]): string {
  if (models.length === 0) return 'no model usage';
  return `${models.length} ${models.length === 1 ? 'model' : 'models'}: ${models.map(model => model.model).join(', ')}`;
}

/** "86%" or "no decisions yet". */
export function autonomyLabel(share: number | null): string {
  return share === null ? 'No decisions yet' : `${Math.round(share * 100)}%`;
}

const CATEGORY_LABELS: Readonly<Record<string, string>> = {
  ui: 'UI', ops: 'Ops', governance: 'Governance', chat: 'Chat', other: 'Other',
};

export function categoryLabel(category: string): string {
  return CATEGORY_LABELS[category] ?? category;
}

const STATE_PRESENTATION: Readonly<Record<MilestoneState, { label: string; tone: StatusTone }>> = {
  proposed: { label: 'Proposed', tone: 'warning' },
  confirmed: { label: 'Confirmed', tone: 'success' },
  rejected: { label: 'Rejected', tone: 'danger' },
};

export function statePresentation(state: string): { label: string; tone: StatusTone } {
  return STATE_PRESENTATION[state as MilestoneState] ?? { label: state, tone: 'neutral' };
}

const DECIDER_KIND_LABELS: Readonly<Record<string, string>> = {
  owner: 'owner', 'team-member': 'team member', operator: 'operator account', engine: 'engine',
};

/** "Decided by Chief of staff (team member)". */
export function decidedByLabel(milestone: Pick<Milestone, 'decidedBy' | 'decidedByKind'>): string | null {
  if (!milestone.decidedBy) return null;
  const kind = milestone.decidedByKind ? DECIDER_KIND_LABELS[milestone.decidedByKind] ?? milestone.decidedByKind : null;
  return kind ? `${milestone.decidedBy} (${kind})` : milestone.decidedBy;
}

/** The hash link of a decision record (`#/decisions/<key>`). */
export function decisionHref(key: string): string {
  return `#/decisions/${encodeURIComponent(key)}`;
}

/** One bar of the header's code change by area, scaled to the largest area. */
export interface AreaBar extends MilestoneAreaChange {
  addedPercent: number;
  removedPercent: number;
}

export function areaBars(areas: readonly MilestoneAreaChange[]): AreaBar[] {
  const largest = Math.max(1, ...areas.map(area => area.linesAdded + area.linesRemoved));
  return areas.map(area => ({
    ...area,
    addedPercent: area.linesAdded / largest * 100,
    removedPercent: area.linesRemoved / largest * 100,
  }));
}

/**
 * A Studio hash route the live frame may load: same origin, the Studio
 * itself. Anything other than a plain `#/...` route is refused, so a
 * screenshot caption cannot point the frame elsewhere.
 */
export function liveRoute(route: string | null): string | null {
  if (!route) return null;
  const trimmed = route.trim();
  return /^#\/[^\s"'<>\\]*$/.test(trimmed) ? trimmed : null;
}

function trimFixed(value: number, digits: number): string {
  return value.toFixed(digits).replace(/\.0+$/, '');
}

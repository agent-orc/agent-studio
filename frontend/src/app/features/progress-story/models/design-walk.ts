import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TaskState } from '../../../models/task.model';

/**
 * Design walks of a project (AGT-5057) as `GET /api/projects/{project}/design-walks`
 * returns them: one entry per weekly walk of the Design lead, newest first.
 */
export interface DesignWalkList {
  readonly project: string;
  readonly walks: readonly DesignWalk[];
}

export interface DesignWalk {
  /** `design-walk-YYYY-MM-DD`, the Friday of the walk. */
  readonly id: string;
  readonly date: string;
  /** ISO week, e.g. `2026-W50`. */
  readonly week: string;
  readonly publishedAt: string;
  readonly previousWalkId: string | null;
  readonly findingCount: number;
  readonly countsByRule: Readonly<Record<string, number>>;
  readonly rules: readonly DesignWalkRuleCount[];
  readonly findings: readonly DesignWalkFinding[];
  readonly proposals: readonly DesignWalkProposal[];
}

interface DesignWalkRuleCount {
  readonly ruleId: string;
  /** The walk reviews soft rules; hard rules block through lint. */
  readonly kind: string;
  readonly statement: string | null;
  readonly count: number;
  /** Difference to the previous walk; null on the first walk. */
  readonly change: number | null;
}

interface DesignWalkCapture {
  readonly walkId: string;
  readonly path: string;
  readonly url: string;
}

export interface DesignWalkFinding {
  readonly view: string;
  readonly theme: string;
  readonly ruleId: string;
  readonly region: string;
  /** Last walk's capture of the same view and theme; null on the first walk or when it is no longer kept. */
  readonly before: DesignWalkCapture | null;
  readonly after: DesignWalkCapture | null;
}

export interface DesignWalkProposal {
  readonly itemId: string;
  readonly title: string;
  /** Team member item state: open, draft, deferred, accepted, rejected, resolved, expired. */
  readonly state: string;
  readonly project: string | null;
  readonly ruleIds: readonly string[];
  readonly cardKey: string | null;
  readonly cardTitle: string | null;
  /** The card's current lane key; null while there is no card or it left the board. */
  readonly lane: string | null;
}

/** Counts per rule kind, in the order soft then hard, for the entry header. */
export function countsByKind(walk: Pick<DesignWalk, 'rules'>): { kind: string; label: string; count: number }[] {
  const totals = new Map<string, number>();
  for (const rule of walk.rules) totals.set(rule.kind, (totals.get(rule.kind) ?? 0) + rule.count);
  return [...totals.entries()]
    .sort(([a], [b]) => KIND_ORDER.indexOf(a) - KIND_ORDER.indexOf(b) || a.localeCompare(b))
    .map(([kind, count]) => ({ kind, label: KIND_LABELS[kind] ?? `${kind} rules`, count }));
}

const KIND_ORDER = ['soft', 'hard'];
const KIND_LABELS: Readonly<Record<string, string>> = { soft: 'Soft rules', hard: 'Hard rules' };

/** "+2", "−1", "±0"; empty on the first walk. */
export function changeLabel(change: number | null): string {
  if (change === null) return '';
  if (change > 0) return `+${change}`;
  if (change < 0) return `−${Math.abs(change)}`;
  return '±0';
}

/** "Week 50 · Friday 11 Dec 2026". */
export function walkTitle(walk: Pick<DesignWalk, 'week' | 'date'>): string {
  const week = Number(walk.week.split('-W')[1]);
  const at = new Date(`${walk.date}T00:00:00Z`);
  const day = Number.isNaN(at.getTime()) ? walk.date
    : `${at.getUTCDate()} ${MONTHS[at.getUTCMonth()]} ${at.getUTCFullYear()}`;
  return Number.isFinite(week) ? `Week ${week} · ${day}` : day;
}

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

/** The walk's state: findings are a review concern, none is good. */
export function walkState(walk: Pick<DesignWalk, 'findingCount'>): { label: string; tone: StatusTone } {
  if (walk.findingCount === 0) return { label: 'No findings', tone: 'success' };
  return { label: `${walk.findingCount} ${walk.findingCount === 1 ? 'finding' : 'findings'}`, tone: 'warning' };
}

/**
 * Where a proposed card stands: waiting for the team lead, declined, or the
 * card's delivery (open, accepted, archived). The lane itself is named and
 * tinted by lane-presentation, not by this state.
 */
export function proposalState(proposal: Pick<DesignWalkProposal, 'state' | 'cardKey' | 'lane'>): { label: string; tone: StatusTone } {
  if (proposal.cardKey) {
    if (proposal.lane === TaskState.Completed) return { label: 'Card done', tone: 'success' };
    if (proposal.lane === TaskState.Archive) return { label: 'Card archived', tone: 'neutral' };
    if (!proposal.lane) return { label: 'Card not on the board', tone: 'neutral' };
    return { label: 'Card open', tone: 'info' };
  }
  switch (proposal.state) {
    case 'open': case 'draft': return { label: 'Waits for the team lead', tone: 'warning' };
    case 'deferred': return { label: 'Deferred', tone: 'neutral' };
    case 'rejected': return { label: 'Declined', tone: 'neutral' };
    case 'expired': return { label: 'Expired', tone: 'neutral' };
    default: return { label: proposal.state, tone: 'neutral' };
  }
}

/** Walks of several projects of one workspace are the same walks; keep each once, newest first. */
export function mergeWalkLists(lists: readonly DesignWalkList[]): DesignWalk[] {
  const byId = new Map<string, DesignWalk>();
  for (const list of lists) for (const walk of list.walks) if (!byId.has(walk.id)) byId.set(walk.id, walk);
  return [...byId.values()].sort((a, b) => b.id.localeCompare(a.id));
}

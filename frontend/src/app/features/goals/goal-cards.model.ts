import type { GoalMilestone } from '../../models/project-goals.model';
import type { GroupedJobs, TaskInfo } from '../../models/task.model';
import { milestonesByDue } from './goal-page.model';

/** One group of U3: a milestone of the goal, a milestone id the goal does not hold, or the cards without milestone. */
export interface GoalCardGroup {
  id: string;
  milestone: GoalMilestone | null;
  /** Title of the group heading; null for an unknown milestone id. */
  title: string | null;
  cards: TaskInfo[];
}

/** Group id of the cards without milestone; the template names it 'none'. */
const NO_MILESTONE = 'none';

/** Every card of the board once; the `review` lane repeats `autoReview` for older clients. */
export function boardCards(grouped: GroupedJobs): TaskInfo[] {
  const seen = new Set<string>();
  return Object.values(grouped).flat().filter(card => {
    const identity = card.taskKey || `${card.watchPath}::${card.id}`;
    if (seen.has(identity)) return false;
    seen.add(identity);
    return true;
  });
}

/** The cards whose direct goal link (AGT-5274) names the goal. */
export function goalCards(cards: readonly TaskInfo[], goalKey: string): TaskInfo[] {
  return cards.filter(card => card.goal?.key?.trim() === goalKey);
}

/**
 * U3 groups: every milestone by due date, then milestone ids the goal does not
 * hold, then "No milestone". Cards in a group keep the order of the longest
 * time in lane first, so the oldest waiting card leads.
 */
export function cardsByMilestone(cards: readonly TaskInfo[], milestones: readonly GoalMilestone[] | undefined): GoalCardGroup[] {
  const byMilestone = new Map<string, TaskInfo[]>();
  for (const card of cards) {
    const id = card.goal?.milestone?.trim() || NO_MILESTONE;
    byMilestone.set(id, [...byMilestone.get(id) ?? [], card]);
  }
  const ordered = milestonesByDue(milestones);
  const known = new Set(ordered.map(milestone => milestone.id));
  const groups: GoalCardGroup[] = ordered.map(milestone =>
    ({ id: milestone.id, milestone, title: milestone.title, cards: byMilestone.get(milestone.id) ?? [] }));
  for (const [id, grouped] of byMilestone) {
    if (id !== NO_MILESTONE && !known.has(id)) groups.push({ id, milestone: null, title: null, cards: grouped });
  }
  const loose = byMilestone.get(NO_MILESTONE);
  if (loose) groups.push({ id: NO_MILESTONE, milestone: null, title: 'No milestone', cards: loose });
  return groups.map(group => ({ ...group, cards: [...group.cards].sort(byTimeInLane) }));
}

/** Time since a moment (a lane entry, a problem start) as "40 min", "26 h" or "6 d"; null without a valid time. */
export function elapsedLabel(since: string | null | undefined, now: number): string | null {
  const entered = since ? Date.parse(since) : Number.NaN;
  if (Number.isNaN(entered)) return null;
  const minutes = Math.max(0, Math.floor((now - entered) / 60_000));
  if (minutes < 60) return `${minutes} min`;
  const hours = Math.floor(minutes / 60);
  return hours < 48 ? `${hours} h` : `${Math.floor(hours / 24)} d`;
}

/** The public card key the task route accepts. */
export function cardKey(card: TaskInfo): string {
  return card.key || card.displayKey || card.id;
}

function byTimeInLane(a: TaskInfo, b: TaskInfo): number {
  return enteredAt(a) - enteredAt(b) || cardKey(a).localeCompare(cardKey(b), undefined, { numeric: true });
}

function enteredAt(card: TaskInfo): number {
  const value = card.enteredLaneAt ? Date.parse(card.enteredLaneAt) : Number.NaN;
  return Number.isNaN(value) ? Number.MAX_SAFE_INTEGER : value;
}

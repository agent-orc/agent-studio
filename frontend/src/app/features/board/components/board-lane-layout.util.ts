/**
 * Board lane layout: which lanes the kanban renders, in which order, and under
 * which container.
 *
 * AGT-2819: this used to live as two large `computed()` bodies inside the `App`
 * shell (`focusGroups` and `laneGroups`). They are pure functions of the grouped
 * feed, so the shell had no reason to own them and no test could reach them
 * without mounting the whole application. They are one unit here, with the lane
 * ordering rules documented where they are decided.
 */
import type { BoardCardReference, GroupedJobs, GroupedJobsResponse, TaskInfo } from '../../../models/task.model';
import { BOARD_INITIAL_LIMIT, BOARD_OPEN_LANE_THRESHOLD, BOARD_PAGE_SIZE, STATE_TO_LANE, TaskState } from '../../../models/task.model';
import type { IconName } from '../../../models/icon-name';
import { lanePresentation } from '../../../models/lane-presentation';
import {
  INTEGRATED_DELIVERY_COLUMN_ID,
  type DeliveryColumnApproval,
  type DeliveryColumnCard,
  type DeliveryColumnRun,
  type DeliveryColumnsResponse,
} from '../../../models/delivery-column.model';
import { DELIVERY_COPY, deliveryColumnTitle } from '../../../models/delivery-presentation';
import { isReadyIntake, splitReadyByPhase } from './ready-lane-split.util';

/** One rendered board lane: its state key, display chrome, and its cards. */
export interface BoardLane {
  state: string;
  title: string;
  icon: IconName;
  jobs: TaskInfo[];
  total?: number;
  wireLane?: keyof GroupedJobs;
  localPaging?: boolean;
}

/** One contiguous board container holding an ordered run of lanes. */
export interface BoardLaneGroup {
  id: string;
  label: string;
  lanes: BoardLane[];
}

/**
 * Board chrome for one lane: its state key, display name, and glyph, all read
 * from the lane presentation catalogue.
 *
 * AGT-2715: the board used to spell out `title:` and `icon:` inline at each of
 * the ~18 lane definitions across the focus list and the lane groups. That is
 * how the board column ended up calling `5-human-review` "Review" while the
 * Result tab called the same lane "Human review lane".
 */
export function laneChrome(state: string): { state: string; title: string; icon: IconName } {
  const lane = lanePresentation(state);
  return { state, title: lane.name, icon: lane.icon };
}

/**
 * The flat focus lane list.
 *
 * ADR-0025: seven lanes. The scan icon is the orchestrator's machine pass; the
 * eye icon is the user's "needs me" lane. Orchestrator prep is no longer a
 * backlog lane: it runs in-place on 1-preparation as the optional pipeline step
 * `pre-orchestrator-prep` (see PipelineCatalogue), so the retired 1a lane is not
 * rendered. Backlog-lane spec: 0-backlog leads the focus list when populated.
 *
 * `3b-code-not-complete` is a hide-when-empty park lane.
 */
export function buildFocusLanes(grouped: GroupedJobs): BoardLane[] {
  const lanes: BoardLane[] = [
    { ...laneChrome(TaskState.Backlog), jobs: grouped.backlog ?? [] },
    { ...laneChrome(TaskState.Preparation), jobs: grouped.preparation },
    { ...laneChrome(TaskState.Ready), jobs: grouped.ready },
    { ...laneChrome(TaskState.Progress), jobs: grouped.progress },
  ];
  if ((grouped.codeNotComplete ?? []).length > 0) {
    lanes.push({ ...laneChrome(TaskState.CodeNotComplete), jobs: grouped.codeNotComplete });
  }
  lanes.push(
    { ...laneChrome(TaskState.AutoReview), jobs: grouped.autoReview },
    { ...laneChrome(TaskState.Escalated), jobs: grouped.escalated ?? [] },
    { ...laneChrome(TaskState.HumanReview), jobs: grouped.humanReview },
    { ...laneChrome(TaskState.Completed), jobs: grouped.completed },
    { ...laneChrome(TaskState.Archive), jobs: grouped.archive ?? [] },
  );
  return lanes;
}

/**
 * Board lane groups. The Increment 3 Taskboard (AGT-5020) names the open
 * workflow Plan, Run and Decide; finished work follows in a quiet Done group:
 *
 *  - backlog ("Plan"):   2-ready, 1-preparation, 0-backlog
 *  - active ("Run"):     3-progress, 4-auto-review
 *  - decide ("Decide"):  5e-escalated, 5-human-review (intervention precedes
 *                        acceptance)
 *  - done ("Done"):      6-completed, 7-archive
 *
 * The container ids stay as they were, so focus keys, scroll memory and the
 * narrow-board switcher keep their keys.
 *
 * The previous human/agent axis suffix was misleading (Backlog mixes agent prep
 * with human triage) and is removed.
 *
 * @param dragActive keeps the otherwise hide-when-empty Escalated lane rendered
 *   while a card is being dragged, so it stays a drop target.
 */
export function buildLaneGroups(grouped: GroupedJobs, dragActive: boolean, paging?: {
  window: Pick<GroupedJobsResponse, 'laneTotals' | 'laneReferences'>;
  localPages: Partial<Record<keyof GroupedJobs, number>>;
  filtered: boolean;
}): BoardLaneGroup[] {
  // Backlog lanes put the most actionable work first; the old order buried
  // Ready under large backlogs.
  //   1. 2-ready      "Ready"              - pick-up candidates
  //   2. 1-preparation                     - in human preparation
  //   3. 0-backlog                         - fresh inbox / triage
  const readySplit = splitReadyByPhase(grouped.ready);
  const backlogLanes: BoardLane[] = [
    { ...laneChrome(TaskState.Ready), jobs: readySplit.humanReady },
  ];
  const readyReferences = paging?.filtered ? undefined : paging?.window.laneReferences?.ready;
  const intakeTotal = readyReferences?.filter(card => isReadyIntake(card.phase)).length ?? readySplit.intake.length;
  if (intakeTotal > 0) {
    // Own "Preparation" lane: only pushed (so only rendered) while the
    // orchestrator-prep/intake loop is actually working a card, so the lane
    // is hidden whenever nothing is mid-preparation.
    backlogLanes.push({ ...laneChrome('2-ready-intake'), jobs: readySplit.intake });
  }
  backlogLanes.push({ ...laneChrome(TaskState.Preparation), jobs: grouped.preparation });
  backlogLanes.push({ ...laneChrome(TaskState.Backlog), jobs: grouped.backlog ?? [] });

  const activeLanes: BoardLane[] = [
    { ...laneChrome(TaskState.Progress), jobs: grouped.progress },
  ];
  // 3b-code-not-complete is a hide-when-empty park lane: the runner moves a
  // task here when it exhausts its auto-pickup retry budget without reaching
  // review, and keeps auto-mode running. It sits at 3-progress / before review
  // so the operator sees stuck work next to what is actively running.
  if ((grouped.codeNotComplete ?? []).length > 0) {
    activeLanes.push({ ...laneChrome(TaskState.CodeNotComplete), jobs: grouped.codeNotComplete });
  }
  activeLanes.push({ ...laneChrome(TaskState.AutoReview), jobs: grouped.autoReview });

  const escalatedJobs = grouped.escalated ?? [];
  // Future option: metadata could apply this empty-lane policy to exception
  // lanes such as 1-preparation. For now it is intentionally Escalated-only.
  const showEscalated = escalatedJobs.length > 0 || dragActive;
  const groups: BoardLaneGroup[] = [
    { id: 'backlog', label: 'Plan', lanes: backlogLanes },
    { id: 'active', label: 'Run', lanes: activeLanes },
    {
      id: 'decide',
      label: 'Decide',
      lanes: [
        // Intervention comes before acceptance in the visible workflow.
        ...(showEscalated ? [{ ...laneChrome(TaskState.Escalated), jobs: escalatedJobs }] : []),
        { ...laneChrome(TaskState.HumanReview), jobs: grouped.humanReview },
      ],
    },
    {
      id: DONE_GROUP_ID,
      label: 'Done',
      lanes: [
        { ...laneChrome(TaskState.Completed), jobs: grouped.completed },
        { ...laneChrome(TaskState.Archive), jobs: grouped.archive ?? [] },
      ],
    },
  ];
  if (!paging) return groups;
  return groups.map(group => ({
    ...group,
    lanes: group.lanes.map(lane => {
      const wireLane = lane.state === '2-ready-intake' ? 'ready' : STATE_TO_LANE[lane.state];
      const total = wireLane === 'ready' && readyReferences
        ? (lane.state === '2-ready-intake' ? intakeTotal : readyReferences.length - intakeTotal)
        : wireLane === 'ready' || paging.filtered
          ? lane.jobs.length : paging.window.laneTotals?.[wireLane] ?? lane.jobs.length;
      const localPaging = paging.filtered || paging.window.laneTotals?.[wireLane] === undefined;
      const shouldLimit = localPaging && (wireLane === 'completed'
        || (paging.filtered && lane.jobs.length > BOARD_OPEN_LANE_THRESHOLD));
      const limit = BOARD_INITIAL_LIMIT + BOARD_PAGE_SIZE * (paging.localPages[wireLane] ?? 0);
      const ordered = shouldLimit && wireLane === 'completed'
        ? [...lane.jobs].sort((a, b) => Date.parse(b.enteredLaneAt ?? b.createdAt) - Date.parse(a.enteredLaneAt ?? a.createdAt)
          || a.taskKey.localeCompare(b.taskKey))
        : lane.jobs;
      return { ...lane, total, wireLane, localPaging, jobs: shouldLimit ? ordered.slice(0, limit) : ordered };
    }),
  }));

}

/** Container id of finished work; it is not open work, so it stays out of the open sum. */
export const DONE_GROUP_ID = 'done';

/**
 * Whether a container shows under the wide-board focus. Done follows Decide:
 * focusing Decide keeps finished work beside it, as when both were one
 * "Done & Decide" container, so focus and card-menu targets are unchanged.
 * The narrow board's switcher still shows one container at a time.
 */
export function groupShownUnderFocus(groupId: string, focus: string | null): boolean {
  return focus === null || groupId === focus || (focus === 'decide' && groupId === DONE_GROUP_ID);
}

/**
 * "3 + 1 + 4 = 8": a group head's sum of its counted lanes (R3); a group with
 * one counted lane shows its count alone.
 */
export function laneGroupSumText(group: BoardLaneGroup): string {
  const counts = countedLanes(group).map(lane => lane.total ?? lane.jobs.length);
  const total = counts.reduce((sum, count) => sum + count, 0);
  return counts.length > 1 ? `${counts.join(' + ')} = ${total}` : String(total);
}

/**
 * "12 open = Plan 5 + Run 3 + Decide 4": the Taskboard headline over the open
 * groups the board renders, so it agrees with every group head (R3).
 */
export function boardOpenSumText(groups: readonly BoardLaneGroup[]): string {
  const open = groups.filter((group) => group.id !== DONE_GROUP_ID);
  const total = open.reduce((sum, group) => sum + laneGroupCount(group), 0);
  return `${total} open = ${open.map((group) => `${group.label} ${laneGroupCount(group)}`).join(' + ')}`;
}

/**
 * Lanes a group count sums (AGT-3590). Archive is terminal and pages its own
 * history, so it stays out, as in the Explorer lane metrics (AGT-2676).
 */
export function countedLanes(group: BoardLaneGroup): BoardLane[] {
  return group.lanes.filter((lane) => lane.state !== TaskState.Archive);
}

/** Cards a lane group holds: the sum of its counted lane counts (R3). */
export function laneGroupCount(group: BoardLaneGroup): number {
  return countedLanes(group).reduce((sum, lane) => sum + (lane.total ?? lane.jobs.length), 0);
}

const EMPTY_GROUPED: GroupedJobs = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
  codeNotComplete: [], autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
};

/**
 * AGT-3038: lane states the board renders under the current container focus,
 * in board order. The card context menu steps only between lanes the operator
 * can see. Only hide-when-empty lanes depend on the feed, and none of them is a
 * manual move target, so an empty feed resolves the same targets as the live
 * board without threading the shell's lane groups down to every card.
 */
export function focusVisibleLaneStates(focusedContainer: string | null): string[] {
  return buildLaneGroups(EMPTY_GROUPED, false)
    .filter((group) => groupShownUnderFocus(group.id, focusedContainer))
    .flatMap((group) => group.lanes.map((lane) => lane.state));
}

/** Container id of the Delivery group; it follows "Done". */
export const DELIVERY_GROUP_ID = 'delivery';

/** One tile in a Delivery column: the board's own task and the release that placed it. */
export interface BoardDeliveryCard {
  task: TaskInfo;
  releaseVersion: string | null;
  rolledBack: boolean;
}

/** One project's release line in a column header. */
export interface BoardDeliveryHeader {
  projectId: string;
  releaseVersion: string | null;
  run: DeliveryColumnRun | null;
  health: string | null;
  approval: DeliveryColumnApproval | null;
}

export interface BoardDeliveryColumn {
  id: string;
  title: string;
  integrated: boolean;
  approvalPending: boolean;
  headers: BoardDeliveryHeader[];
  landed: BoardDeliveryCard[];
  waiting: BoardDeliveryCard[];
  total: number;
  waitingTotal: number;
  limit: number;
  missing: BoardCardReference[];
}

/** The Delivery group; `count` is the sum of the tiles every column shows. */
export interface BoardDeliveryGroup {
  id: string;
  label: string;
  columns: BoardDeliveryColumn[];
  count: number;
}

interface DeliveryTask {
  identity: string;
  reference: BoardCardReference;
  task?: TaskInfo;
}

interface PlacedCard {
  entry: DeliveryTask;
  releaseVersion: string | null;
  rolledBack: boolean;
  position: number;
}

/**
 * The Delivery group (AGT-3276 D5 L-B): an Integrated column, then one column
 * per environment in lifecycle order, built from the `deploy/lanes` read model.
 *
 * Columns of several projects merge by column id in read-model order. A column
 * lists its landed cards first, then its waiting cards; a rolled-back card
 * waits again with its flag. Board references carry the total membership
 * through paging. Only the displayed slice needs full task cards.
 *
 * @param furthestOnly display option: each card shows once, landed in the
 *   furthest column it reached, or waiting in its first column when it has
 *   landed nowhere.
 */
export function buildDeliveryGroup(
  responses: readonly DeliveryColumnsResponse[],
  tasks: readonly TaskInfo[],
  furthestOnly: boolean,
  paging?: {
    references: readonly BoardCardReference[];
    hydrated: ReadonlyMap<string, TaskInfo>;
    pages: Readonly<Record<string, number>>;
  },
): BoardDeliveryGroup {
  const byKey = new Map<string, DeliveryTask>();
  for (const reference of paging?.references ?? []) {
    const identity = deliveryRef(reference.projectName, reference.key);
    byKey.set(identity, { identity, reference, task: paging?.hydrated.get(identity) });
  }
  for (const task of tasks) {
    const key = task.key || task.displayKey || task.id;
    const identity = deliveryRef(task.projectName, key);
    const reference = { projectName: task.projectName, key, enteredLaneAt: task.enteredLaneAt ?? task.createdAt };
    const entry = { identity, reference, task };
    for (const alias of [task.taskKey, task.key, task.displayKey, key]) {
      if (alias) byKey.set(deliveryRef(task.projectName, alias), entry);
    }
  }
  // Columns of several projects merge by id; a column new to the merge sits
  // right after its predecessor in its own project, so every project's
  // lifecycle order survives.
  const ordered: BoardDeliveryColumn[] = [];
  const landed: PlacedCard[] = [];
  const waiting: PlacedCard[] = [];
  const resolve = (project: string, card: DeliveryColumnCard, position: number, into: PlacedCard[]) => {
    const entry = byKey.get(deliveryRef(project, card.key));
    if (entry) into.push({ entry, releaseVersion: card.releaseVersion, rolledBack: card.rolledBack, position });
  };
  for (const response of responses) {
    let previous = -1;
    for (const column of response.columns ?? []) {
      const integrated = column.id === INTEGRATED_DELIVERY_COLUMN_ID;
      let index = ordered.findIndex((item) => item.id === column.id);
      if (index < 0) {
        index = previous + 1;
        ordered.splice(index, 0, {
          id: column.id, title: deliveryColumnTitle(column), integrated, approvalPending: false,
          headers: [], landed: [], waiting: [], total: 0, waitingTotal: 0, limit: 0, missing: [],
        });
      }
      previous = index;
      const merged = ordered[index];
      merged.approvalPending ||= column.pendingApproval !== null;
      if (!integrated) {
        merged.headers.push({
          projectId: response.projectId, releaseVersion: column.currentRelease?.version ?? null,
          run: column.lastRun, health: column.health, approval: column.pendingApproval,
        });
      }
    }
  }
  const positionOf = new Map(ordered.map((column, index) => [column.id, index]));
  for (const response of responses) {
    for (const column of response.columns ?? []) {
      const position = positionOf.get(column.id)!;
      column.landed.forEach((card) => resolve(response.projectId, card, position, landed));
      const shown = new Set([...column.landed, ...column.waiting].map((card) => card.key.toLowerCase()));
      [...column.waiting, ...column.rolledBack.filter((card) => !shown.has(card.key.toLowerCase()))]
        .forEach((card) => resolve(response.projectId, card, position, waiting));
    }
  }
  const furthest = new Map<string, number>();
  const firstWait = new Map<string, number>();
  for (const card of landed) furthest.set(card.entry.identity, Math.max(furthest.get(card.entry.identity) ?? -1, card.position));
  for (const card of waiting) firstWait.set(card.entry.identity, Math.min(firstWait.get(card.entry.identity) ?? Infinity, card.position));
  const keepLanded = (card: PlacedCard) => !furthestOnly || furthest.get(card.entry.identity) === card.position;
  const keepWaiting = (card: PlacedCard) => !furthestOnly
    || (!furthest.has(card.entry.identity) && firstWait.get(card.entry.identity) === card.position);
  ordered.forEach((column, index) => {
    const columnLanded = uniqueTiles(landed.filter(card => card.position === index && keepLanded(card)));
    const columnWaiting = column.integrated ? []
      : uniqueTiles(waiting.filter(card => card.position === index && keepWaiting(card)));
    if (column.integrated) {
      columnLanded.sort((a, b) => Date.parse(b.entry.reference.enteredLaneAt) - Date.parse(a.entry.reference.enteredLaneAt)
        || a.entry.identity.localeCompare(b.entry.identity));
    }
    column.waitingTotal = columnWaiting.length;
    column.total = columnLanded.length + columnWaiting.length;
    column.limit = paging ? BOARD_INITIAL_LIMIT + BOARD_PAGE_SIZE * (paging.pages[column.id] ?? 0) : column.total;
    const fill = (rows: readonly PlacedCard[], into: BoardDeliveryCard[]) => {
      for (const { entry, releaseVersion, rolledBack } of rows) {
        if (entry.task) into.push({ task: entry.task, releaseVersion, rolledBack });
        else column.missing.push(entry.reference);
      }
    };
    fill(columnLanded.slice(0, column.limit), column.landed);
    fill(columnWaiting.slice(0, Math.max(0, column.limit - columnLanded.length)), column.waiting);
  });
  return {
    id: DELIVERY_GROUP_ID,
    label: DELIVERY_COPY.groupLabel,
    columns: ordered,
    count: ordered.reduce((sum, column) => sum + column.total, 0),
  };
}

export function deliveryRef(project: string, key: string): string {
  return `${project.toLowerCase()}::${key.toLowerCase()}`;
}

function uniqueTiles(cards: PlacedCard[]): PlacedCard[] {
  const seen = new Set<string>();
  return cards.filter(({ entry }) => !seen.has(entry.identity) && seen.add(entry.identity));
}

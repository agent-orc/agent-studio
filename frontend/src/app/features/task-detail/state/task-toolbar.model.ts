import type { MenuItem } from '@studio/ui/components/menu/index';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TaskRunActivityKind } from '../../../models/task.model';
import type { RunActivityBadge } from '../../../services/run-activity.util';
import type { AcceptanceRefusal } from './acceptance-refusal.model';

const RUN_ACTIVITY_TONES: Readonly<Record<TaskRunActivityKind, StatusTone>> = {
  active: 'running',
  'continuing-after-restart': 'running',
  'failed-backoff': 'danger',
  'failed-idle': 'danger',
  'no-active-run': 'neutral',
};

/** Tone of the run-activity state in the task header; an unknown kind reads neutral. */
export function runActivityTone(kind: string): StatusTone {
  return RUN_ACTIVITY_TONES[kind as TaskRunActivityKind] ?? 'neutral';
}

/** Where the lane pager stands for the open task. */
export interface StudioTabPager {
  position: number;
  total: number;
  laneState: string;
}

/** One navigable lane in the task header's lane dropdown. */
interface StudioLaneOption {
  state: string;
  label: string;
}

/**
 * The triage cluster's rendered state. The decisions behind it (which action is
 * primary, whether git provenance has settled) stay with the shell, which owns
 * the task detail instance they are read from.
 */
export interface StudioTabTriage {
  hasActions: boolean;
  primaryId: string | null;
  primaryLabel: string;
  primaryTooltip: string;
  awaitingGit: boolean;
  blockedByIntegration: boolean;
  /** AGT-2795: the primary move is refused by a pending decision; the tooltip says which. */
  blockedByDecision?: boolean;
  actingId: string | null;
  menuItems: MenuItem[];
  /** AGT-3704: why the Human Review Accept is held or was refused, shown before it. */
  refusal?: AcceptanceRefusal | null;
}

/**
 * Everything the Increment 3 task header (AGT-5021) shows beside the task's
 * own identity: the run badge, the lane pager and its lane, and the triage
 * cluster. The Studio shell derives it and the header renders it.
 */
export interface TaskToolbar {
  runActivity: RunActivityBadge | null;
  pager: StudioTabPager;
  laneOptions: readonly StudioLaneOption[];
  triage: StudioTabTriage;
}

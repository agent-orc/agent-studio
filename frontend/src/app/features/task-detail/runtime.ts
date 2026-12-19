/**
 * Eager task-detail contracts used by the board and application shell.
 *
 * Keep this entrypoint free of components so importing selection and triage
 * state does not pull the task-detail view into the initial bundle.
 */
export { TaskSelectionService } from './state/task-selection.service';
export { TriageController } from './state/triage-controller.service';
export { LanePagerService } from './state/lane-pager.service';
export { AcceptanceRefusalActions } from './state/acceptance-refusal-actions.service';
export { ExclusiveMarkActions, exclusiveMenuItems, exclusiveTriageButton } from './state/exclusive-mark-actions.service';
export {
  AcceptanceRefusalStore,
  acceptanceRefusalFor,
  acceptanceRefusalTooltip,
} from './state/acceptance-refusal.model';
export {
  overflowActionsFor,
  primaryActionFor,
  primaryActionForTask,
  laneLabelFor,
  mergeAcceptViewFor,
  acceptanceRequiresIntegration,
  acceptanceHoldReason,
  LANE_LABELS,
  triageDecisionRefusal,
  triageDecisionRowState,
  type MergeAcceptView,
  type TriageActionPayload,
  type TriageButton,
} from './state/triage-actions.model';
export { isHeldRequeue } from './state/isolation-requeue';
export type { StudioTabPager, StudioTabTriage, TaskToolbar } from './state/task-toolbar.model';
export { taskDetailPrimaryShortcutTooltip } from './task-detail-keyboard.util';

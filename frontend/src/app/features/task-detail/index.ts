/**
 * Task-detail feature public API. Cycle 9h / ADR-0034.
 *
 * Sub-components (task-header, command-deck, task-summary-tiles, git-pane,
 * hygiene-strip, log-overlay, prompt-pane, protocol-pane, relations-pane)
 * are private to the feature.
 * The lane-action primary button + overflow menu render inside the
 * Increment 3 `task-header` (AGT-5021); the catalogue is headless in
 * `state/triage-actions.model.ts`.
 * Hygiene helpers + parsers used cross-feature stay exported.
 */
export { TaskDetailComponent } from './task-detail';
export { DetailLoadErrorComponent } from './components/detail-load-error/detail-load-error.component';
export { TaskDetailLoadSectionsComponent } from './components/task-detail-load-sections/task-detail-load-sections.component';
// AGT-2069 — exported for the planning-visibility visual harness
// (src/mockups/planning-visibility). The panel is otherwise rendered only from
// the feature-internal overview pane; the barrel export keeps the mockup on the
// public API instead of piercing the feature boundary (ADR-0034).
export { PlanningSpawnPanelComponent } from './components/planning-spawn-panel/planning-spawn-panel.component';
export { TaskSelectionService } from './state/task-selection.service';
export { TriageController } from './state/triage-controller.service';
export { LanePagerService } from './state/lane-pager.service';
export {
  overflowActionsFor,
  primaryActionFor,
  laneLabelFor,
  mergeAcceptViewFor,
  acceptanceRequiresIntegration,
  acceptanceHoldReason,
  LANE_LABELS,
  type MergeAcceptView,
  type TriageActionPayload,
  type TriageButton,
} from './state/triage-actions.model';
export { HygieneStripComponent } from './components/hygiene-strip/hygiene-strip/hygiene-strip.component';
export { ProjectHygieneBadgeComponent } from './components/hygiene-strip/project-hygiene-badge/project-hygiene-badge.component';
export { ActivityLogViewComponent } from './components/activity-log-view/activity-log-view';
export { ResultViewComponent } from './components/protocol-pane/result-view/result-view.component';
export type { ProtocolVerdict } from './components/protocol-pane/protocol-verdict';
export {
  parseActivityLog,
  buildConversationTurns,
  type ActivityLogGroup,
  type ActivityLogKind,
} from './activity-log';
export {
  classifyOutcome,
  type OutcomeAssessment,
  type QuickReply,
} from './components/agent-outcome.util';

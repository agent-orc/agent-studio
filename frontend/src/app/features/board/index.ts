/**
 * Board feature public API. Cycle 9h / ADR-0034: anything outside
 * `features/board/` should import from this barrel, not from internal
 * files. Enforced softly by the `no-restricted-imports` ESLint rule.
 */

// state
export { BoardFiltersService, type ActiveFilterPill } from './state/board-filters.service';
export { BoardFeedService } from './state/board-feed.service';
export { LaneCollapseService } from './state/lane-collapse.service';
export { CreateTaskFormService } from './state/create-task-form.service';
export { BoardMutationsService } from './state/board-mutations.service';
export { BoardDragStateService } from './state/board-drag-state.service';

// components
export { BoardSearchIconComponent } from './components/board-search-icon/board-search-icon.component';
export { ActiveBoardFiltersComponent } from './components/active-board-filters/active-board-filters.component';
export { TagFiltersComponent } from '../../components/tag-filters/tag-filters.component';
export type { PendingAttachment } from './components/create-task-dialog/create-task-dialog.component';
export { BulkLaneActionsComponent } from './components/bulk-lane-actions/bulk-lane-actions.component';
export type { TypeFilterOption } from './components/kanban-filter-sidesheet/kanban-filter-sidesheet.component';
export { TaskCardComponent } from './components/task-card/task-card.component';
export { TaskColumnComponent } from './components/task-column/task-column';
export { BoardGroupSwitcherComponent } from './components/board-group-switcher/board-group-switcher';
export { BoardTaskListComponent } from './components/board-task-list/board-task-list';
export { ServerCheckoutBoardNoticeComponent } from './components/server-checkout-board-notice/server-checkout-board-notice.component';
export { BoardHeadlineComponent } from './components/board-headline/board-headline';
export {
  buildGitStateBadge,
  buildMergeSignal,
  type GitStateBadge,
  type GitStateBadgeKind,
  type MergeSignalView,
  type MergeSignalSegment,
} from './components/task-card/task-card-view-model';

// utilities
export { splitReadyByPhase } from './components/ready-lane-split.util';
export {
  buildDeliveryGroup,
  buildLaneGroups,
  countedLanes,
  laneChrome,
  laneGroupCount,
  laneGroupSumText,
  DELIVERY_GROUP_ID,
  groupShownUnderFocus,
  type BoardDeliveryColumn,
  type BoardDeliveryGroup,
  type BoardLaneGroup,
} from './components/board-lane-layout.util';
export { groupReviewJobs } from './components/review-grouping.util';
export { flattenGrouped } from './components/grouped-jobs.util';

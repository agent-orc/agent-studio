/** Shell feature public API. Cycle 9h / ADR-0034. */
// Workspace state (overlays, selection, UI preferences) lives in core/workspace (frontend layering F03).
export { StatusBarComponent } from './components/status-bar/status-bar';
// AutoReviewIndicatorComponent and StatusBarUsageHostComponent are legacy-layout chrome; see ./lazy.
export { AccountControlComponent } from './components/account-control/account-control';
export { WorkspaceBannerComponent } from './components/workspace-banner/workspace-banner';
export { WorkspaceOverlaysHostComponent } from './components/workspace-overlays-host/workspace-overlays-host.component';
export { FirstRunLaunchService } from './state/first-run-launch.service';
export { ProjectDragDropService } from './state/project-drag-drop.service';
